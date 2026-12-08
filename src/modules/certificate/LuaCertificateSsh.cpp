#include "certificate/LuaCertificate.h"
#include "certificate/LuaCertificateBcrypt.h"
#include "certificate/LuaCertificateSsh.h"
#include <openssl/bn.h>
#include <openssl/core_names.h>
#include <openssl/err.h>
#include <openssl/evp.h>
#include <openssl/param_build.h>
#include <openssl/rand.h>
#include <memory>
#include <stdint.h>
#include <string.h>
#include <vector>

#define SSH_PRIVATE_BEGIN "-----BEGIN OPENSSH PRIVATE KEY-----"
#define SSH_PRIVATE_END   "-----END OPENSSH PRIVATE KEY-----"
#define SSH_AUTH_MAGIC    "openssh-key-v1"
#define SSH_BCRYPT_SALT   16
#define SSH_BCRYPT_ROUNDS 16
#define SSH_AES_KEY       32
#define SSH_AES_IV        16

typedef std::unique_ptr<BIGNUM, decltype(&BN_free)> Bignum;

static Bignum NewBignum() {
	return Bignum(BN_new(), BN_free);
}

// Writing

static void PutUint32(std::string* out, uint32_t value) {
	out->push_back((char)((value >> 24) & 0xff));
	out->push_back((char)((value >> 16) & 0xff));
	out->push_back((char)((value >> 8) & 0xff));
	out->push_back((char)(value & 0xff));
}

static void PutBytes(std::string* out, const void* data, size_t length) {
	PutUint32(out, (uint32_t)length);
	out->append((const char*)data, length);
}

static void PutText(std::string* out, const char* text) {
	PutBytes(out, text, strlen(text));
}

// An SSH mpint: big-endian, no redundant leading zeros, a zero byte in front of a set top bit.
static void PutBignum(std::string* out, const BIGNUM* number) {
	int size = BN_num_bytes(number);
	if (size == 0) {
		PutUint32(out, 0);
		return;
	}
	std::string bytes((size_t)size + 1, '\0');
	BN_bn2bin(number, (unsigned char*)&bytes[1]);
	if (((unsigned char)bytes[1] & 0x80) == 0)
		PutBytes(out, bytes.data() + 1, (size_t)size);
	else
		PutBytes(out, bytes.data(), (size_t)size + 1);
}

// Reading

struct SshReader {
	const unsigned char* data;
	size_t               remaining;

	bool ReadUint32(uint32_t* value) {
		if (remaining < 4)
			return false;
		*value = ((uint32_t)data[0] << 24) | ((uint32_t)data[1] << 16) | ((uint32_t)data[2] << 8) | data[3];
		data += 4;
		remaining -= 4;
		return true;
	}

	bool ReadBytes(const unsigned char** bytes, size_t* length) {
		uint32_t size = 0;
		if (!ReadUint32(&size) || size > remaining)
			return false;
		*bytes = data;
		*length = size;
		data += size;
		remaining -= size;
		return true;
	}

	bool ReadText(std::string* text) {
		const unsigned char* bytes = NULL;
		size_t               length = 0;
		if (!ReadBytes(&bytes, &length))
			return false;
		text->assign((const char*)bytes, length);
		return true;
	}

	bool ReadBignum(Bignum* number) {
		const unsigned char* bytes = NULL;
		size_t               length = 0;
		if (!ReadBytes(&bytes, &length))
			return false;
		number->reset(BN_bin2bn(bytes, (int)length, NULL));
		return number->get() != NULL;
	}
};

// Base64

static const char base64Alphabet[] = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";

std::string CertificateSshBase64(const std::string& bytes, bool padded) {
	std::string text;
	size_t i = 0;
	for (; i + 2 < bytes.size(); i += 3) {
		uint32_t group = ((unsigned char)bytes[i] << 16) | ((unsigned char)bytes[i + 1] << 8) | (unsigned char)bytes[i + 2];
		text.push_back(base64Alphabet[(group >> 18) & 63]);
		text.push_back(base64Alphabet[(group >> 12) & 63]);
		text.push_back(base64Alphabet[(group >> 6) & 63]);
		text.push_back(base64Alphabet[group & 63]);
	}
	size_t left = bytes.size() - i;
	if (left > 0) {
		uint32_t group = (unsigned char)bytes[i] << 16;
		if (left == 2)
			group |= (unsigned char)bytes[i + 1] << 8;
		text.push_back(base64Alphabet[(group >> 18) & 63]);
		text.push_back(base64Alphabet[(group >> 12) & 63]);
		if (left == 2)
			text.push_back(base64Alphabet[(group >> 6) & 63]);
		if (padded)
			text.append(left == 2 ? "=" : "==");
	}
	return text;
}

static bool DecodeBase64(const char* begin, const char* end, std::string* out) {
	uint32_t group = 0;
	int      bits  = 0;
	for (const char* cursor = begin; cursor < end; cursor++) {
		char c = *cursor;
		if (c == '=' || c == '\n' || c == '\r' || c == ' ' || c == '\t')
			continue;
		const char* position = (c == '\0') ? NULL : strchr(base64Alphabet, c);
		if (!position)
			return false;
		group = (group << 6) | (uint32_t)(position - base64Alphabet);
		bits += 6;
		if (bits >= 8) {
			bits -= 8;
			out->push_back((char)((group >> bits) & 0xff));
		}
	}
	return true;
}

// Public key

static const char* SshCurveName(EVP_PKEY* key) {
	char   name[64];
	size_t length = 0;
	if (EVP_PKEY_get_utf8_string_param(key, OSSL_PKEY_PARAM_GROUP_NAME, name, sizeof(name), &length) != 1)
		return NULL;
	if (strcmp(name, "prime256v1") == 0 || strcmp(name, "P-256") == 0 || strcmp(name, "secp256r1") == 0)
		return "nistp256";
	if (strcmp(name, "secp384r1") == 0 || strcmp(name, "P-384") == 0)
		return "nistp384";
	return NULL;
}

static bool GetPublicPoint(EVP_PKEY* key, std::string* point) {
	size_t length = 0;
	if (EVP_PKEY_get_octet_string_param(key, OSSL_PKEY_PARAM_PUB_KEY, NULL, 0, &length) != 1)
		return false;
	point->assign(length, '\0');
	return EVP_PKEY_get_octet_string_param(key, OSSL_PKEY_PARAM_PUB_KEY, (unsigned char*)&(*point)[0], length, &length) == 1;
}

static bool GetKeyBignum(EVP_PKEY* key, const char* name, Bignum* number) {
	BIGNUM* raw = NULL;
	if (EVP_PKEY_get_bn_param(key, name, &raw) != 1)
		return false;
	number->reset(raw);
	return true;
}

bool CertificateSshPublicBlob(EVP_PKEY* key, std::string* blob, std::string* algorithm, std::string* error) {
	blob->clear();
	switch (EVP_PKEY_get_base_id(key)) {
	case EVP_PKEY_ED25519: {
		unsigned char raw[32];
		size_t        length = sizeof(raw);
		if (EVP_PKEY_get_raw_public_key(key, raw, &length) != 1 || length != sizeof(raw)) {
			*error = "could not read the Ed25519 public key";
			return false;
		}
		*algorithm = "ssh-ed25519";
		PutText(blob, "ssh-ed25519");
		PutBytes(blob, raw, length);
		return true;
	}
	case EVP_PKEY_RSA: {
		Bignum n = NewBignum();
		Bignum e = NewBignum();
		if (!GetKeyBignum(key, OSSL_PKEY_PARAM_RSA_N, &n) || !GetKeyBignum(key, OSSL_PKEY_PARAM_RSA_E, &e)) {
			*error = "could not read the RSA public key";
			return false;
		}
		*algorithm = "ssh-rsa";
		PutText(blob, "ssh-rsa");
		PutBignum(blob, e.get());
		PutBignum(blob, n.get());
		return true;
	}
	case EVP_PKEY_EC: {
		const char* curve = SshCurveName(key);
		std::string point;
		if (!curve) {
			*error = "SSH supports only the P-256 and P-384 curves";
			return false;
		}
		if (!GetPublicPoint(key, &point)) {
			*error = "could not read the EC public key";
			return false;
		}
		*algorithm = std::string("ecdsa-sha2-") + curve;
		PutText(blob, algorithm->c_str());
		PutText(blob, curve);
		PutBytes(blob, point.data(), point.size());
		return true;
	}
	default:
		*error = "only RSA, EC and Ed25519 keys have an SSH form";
		return false;
	}
}

// Private key, writing

static bool AppendPrivateFields(EVP_PKEY* key, std::string* out, std::string* error) {
	switch (EVP_PKEY_get_base_id(key)) {
	case EVP_PKEY_ED25519: {
		unsigned char seed[32];
		unsigned char pub[32];
		size_t        seedLength = sizeof(seed);
		size_t        pubLength  = sizeof(pub);
		if (EVP_PKEY_get_raw_private_key(key, seed, &seedLength) != 1 || EVP_PKEY_get_raw_public_key(key, pub, &pubLength) != 1) {
			*error = "could not read the Ed25519 key";
			return false;
		}
		std::string pair((const char*)seed, seedLength);
		pair.append((const char*)pub, pubLength);
		PutBytes(out, pub, pubLength);
		PutBytes(out, pair.data(), pair.size());
		return true;
	}
	case EVP_PKEY_RSA: {
		Bignum n = NewBignum();
		Bignum e = NewBignum();
		Bignum d = NewBignum();
		Bignum p = NewBignum();
		Bignum q = NewBignum();
		Bignum iqmp = NewBignum();
		if (!GetKeyBignum(key, OSSL_PKEY_PARAM_RSA_N, &n) || !GetKeyBignum(key, OSSL_PKEY_PARAM_RSA_E, &e)
			|| !GetKeyBignum(key, OSSL_PKEY_PARAM_RSA_D, &d) || !GetKeyBignum(key, OSSL_PKEY_PARAM_RSA_FACTOR1, &p)
			|| !GetKeyBignum(key, OSSL_PKEY_PARAM_RSA_FACTOR2, &q) || !GetKeyBignum(key, OSSL_PKEY_PARAM_RSA_COEFFICIENT1, &iqmp)) {
			*error = "could not read the RSA key";
			return false;
		}
		PutBignum(out, n.get());
		PutBignum(out, e.get());
		PutBignum(out, d.get());
		PutBignum(out, iqmp.get());
		PutBignum(out, p.get());
		PutBignum(out, q.get());
		return true;
	}
	case EVP_PKEY_EC: {
		const char* curve = SshCurveName(key);
		std::string point;
		Bignum      d = NewBignum();
		if (!curve) {
			*error = "SSH supports only the P-256 and P-384 curves";
			return false;
		}
		if (!GetPublicPoint(key, &point) || !GetKeyBignum(key, OSSL_PKEY_PARAM_PRIV_KEY, &d)) {
			*error = "could not read the EC key";
			return false;
		}
		PutText(out, curve);
		PutBytes(out, point.data(), point.size());
		PutBignum(out, d.get());
		return true;
	}
	default:
		*error = "only RSA, EC and Ed25519 keys have an SSH form";
		return false;
	}
}

// AES-256-CTR is its own inverse, so the same call encrypts and decrypts.
static bool ApplyAesCtr(const unsigned char* material, const std::string& input, std::string* output) {
	EVP_CIPHER_CTX* context = EVP_CIPHER_CTX_new();
	if (!context)
		return false;
	output->assign(input.size(), '\0');
	int  written = 0;
	bool ok = EVP_EncryptInit_ex(context, EVP_aes_256_ctr(), NULL, material, material + SSH_AES_KEY) == 1
		&& EVP_EncryptUpdate(context, (unsigned char*)&(*output)[0], &written, (const unsigned char*)input.data(), (int)input.size()) == 1
		&& (size_t)written == input.size();
	EVP_CIPHER_CTX_free(context);
	return ok;
}

bool CertificateSshWritePrivateKey(EVP_PKEY* key, const char* password, size_t passwordLength, std::string* text, std::string* error) {
	std::string blob;
	std::string algorithm;
	if (!CertificateSshPublicBlob(key, &blob, &algorithm, error))
		return false;

	uint32_t check = 0;
	if (RAND_bytes((unsigned char*)&check, sizeof(check)) != 1) {
		*error = "could not get random bytes";
		return false;
	}
	std::string section;
	PutUint32(&section, check);
	PutUint32(&section, check);
	PutText(&section, algorithm.c_str());
	if (!AppendPrivateFields(key, &section, error))
		return false;
	PutText(&section, "");

	size_t blockSize = password ? 16 : 8;
	for (unsigned char padding = 1; section.size() % blockSize != 0; padding++)
		section.push_back((char)padding);

	std::string kdfOptions;
	const char* cipherName = "none";
	const char* kdfName    = "none";
	if (password) {
		unsigned char salt[SSH_BCRYPT_SALT];
		unsigned char material[SSH_AES_KEY + SSH_AES_IV];
		if (RAND_bytes(salt, sizeof(salt)) != 1) {
			*error = "could not get random bytes";
			return false;
		}
		if (!CertificateBcryptPbkdf((const unsigned char*)password, passwordLength, salt, sizeof(salt), material, sizeof(material), SSH_BCRYPT_ROUNDS)) {
			*error = "could not derive the encryption key";
			return false;
		}
		std::string encrypted;
		if (!ApplyAesCtr(material, section, &encrypted)) {
			*error = "encryption failed";
			return false;
		}
		section = encrypted;
		PutBytes(&kdfOptions, salt, sizeof(salt));
		PutUint32(&kdfOptions, SSH_BCRYPT_ROUNDS);
		cipherName = "aes256-ctr";
		kdfName    = "bcrypt";
	}

	std::string file(SSH_AUTH_MAGIC, sizeof(SSH_AUTH_MAGIC) - 1);
	file.push_back('\0');
	PutText(&file, cipherName);
	PutText(&file, kdfName);
	PutBytes(&file, kdfOptions.data(), kdfOptions.size());
	PutUint32(&file, 1);
	PutBytes(&file, blob.data(), blob.size());
	PutBytes(&file, section.data(), section.size());

	std::string encoded = CertificateSshBase64(file, true);
	text->assign(SSH_PRIVATE_BEGIN "\n");
	for (size_t i = 0; i < encoded.size(); i += 70) {
		text->append(encoded, i, 70);
		text->push_back('\n');
	}
	text->append(SSH_PRIVATE_END "\n");
	return true;
}

// Private key, reading

static EVP_PKEY* BuildFromData(const char* name, OSSL_PARAM_BLD* builder) {
	OSSL_PARAM*   params = OSSL_PARAM_BLD_to_param(builder);
	EVP_PKEY_CTX* context = EVP_PKEY_CTX_new_from_name(NULL, name, NULL);
	EVP_PKEY*     key = NULL;
	if (params && context && EVP_PKEY_fromdata_init(context) == 1)
		EVP_PKEY_fromdata(context, &key, EVP_PKEY_KEYPAIR, params);
	EVP_PKEY_CTX_free(context);
	OSSL_PARAM_free(params);
	return key;
}

static EVP_PKEY* ReadRsaKey(SshReader* reader) {
	Bignum n = NewBignum();
	Bignum e = NewBignum();
	Bignum d = NewBignum();
	Bignum iqmp = NewBignum();
	Bignum p = NewBignum();
	Bignum q = NewBignum();
	if (!reader->ReadBignum(&n) || !reader->ReadBignum(&e) || !reader->ReadBignum(&d)
		|| !reader->ReadBignum(&iqmp) || !reader->ReadBignum(&p) || !reader->ReadBignum(&q))
		return NULL;

	Bignum one = NewBignum();
	Bignum pMinusOne = NewBignum();
	Bignum qMinusOne = NewBignum();
	Bignum dmp1 = NewBignum();
	Bignum dmq1 = NewBignum();
	BN_CTX* arithmetic = BN_CTX_new();
	bool derived = arithmetic && BN_one(one.get())
		&& BN_sub(pMinusOne.get(), p.get(), one.get()) && BN_sub(qMinusOne.get(), q.get(), one.get())
		&& BN_mod(dmp1.get(), d.get(), pMinusOne.get(), arithmetic) && BN_mod(dmq1.get(), d.get(), qMinusOne.get(), arithmetic);
	BN_CTX_free(arithmetic);
	if (!derived)
		return NULL;

	OSSL_PARAM_BLD* builder = OSSL_PARAM_BLD_new();
	if (!builder)
		return NULL;
	bool pushed = OSSL_PARAM_BLD_push_BN(builder, OSSL_PKEY_PARAM_RSA_N, n.get())
		&& OSSL_PARAM_BLD_push_BN(builder, OSSL_PKEY_PARAM_RSA_E, e.get())
		&& OSSL_PARAM_BLD_push_BN(builder, OSSL_PKEY_PARAM_RSA_D, d.get())
		&& OSSL_PARAM_BLD_push_BN(builder, OSSL_PKEY_PARAM_RSA_FACTOR1, p.get())
		&& OSSL_PARAM_BLD_push_BN(builder, OSSL_PKEY_PARAM_RSA_FACTOR2, q.get())
		&& OSSL_PARAM_BLD_push_BN(builder, OSSL_PKEY_PARAM_RSA_EXPONENT1, dmp1.get())
		&& OSSL_PARAM_BLD_push_BN(builder, OSSL_PKEY_PARAM_RSA_EXPONENT2, dmq1.get())
		&& OSSL_PARAM_BLD_push_BN(builder, OSSL_PKEY_PARAM_RSA_COEFFICIENT1, iqmp.get());
	EVP_PKEY* key = pushed ? BuildFromData("RSA", builder) : NULL;
	OSSL_PARAM_BLD_free(builder);
	return key;
}

static EVP_PKEY* ReadEcKey(SshReader* reader, const std::string& algorithm) {
	std::string curve;
	const unsigned char* point = NULL;
	size_t pointLength = 0;
	Bignum d = NewBignum();
	if (!reader->ReadText(&curve) || !reader->ReadBytes(&point, &pointLength) || !reader->ReadBignum(&d))
		return NULL;

	const char* group = NULL;
	if (curve == "nistp256" && algorithm == "ecdsa-sha2-nistp256")
		group = "P-256";
	else if (curve == "nistp384" && algorithm == "ecdsa-sha2-nistp384")
		group = "P-384";
	if (!group)
		return NULL;

	OSSL_PARAM_BLD* builder = OSSL_PARAM_BLD_new();
	if (!builder)
		return NULL;
	bool pushed = OSSL_PARAM_BLD_push_utf8_string(builder, OSSL_PKEY_PARAM_GROUP_NAME, group, 0)
		&& OSSL_PARAM_BLD_push_octet_string(builder, OSSL_PKEY_PARAM_PUB_KEY, point, pointLength)
		&& OSSL_PARAM_BLD_push_BN(builder, OSSL_PKEY_PARAM_PRIV_KEY, d.get());
	EVP_PKEY* key = pushed ? BuildFromData("EC", builder) : NULL;
	OSSL_PARAM_BLD_free(builder);
	return key;
}

static EVP_PKEY* ReadEd25519Key(SshReader* reader) {
	const unsigned char* pub = NULL;
	const unsigned char* pair = NULL;
	size_t pubLength = 0;
	size_t pairLength = 0;
	if (!reader->ReadBytes(&pub, &pubLength) || !reader->ReadBytes(&pair, &pairLength) || pubLength != 32 || pairLength != 64)
		return NULL;

	EVP_PKEY* key = EVP_PKEY_new_raw_private_key(EVP_PKEY_ED25519, NULL, pair, 32);
	if (!key)
		return NULL;
	unsigned char derived[32];
	size_t        derivedLength = sizeof(derived);
	if (EVP_PKEY_get_raw_public_key(key, derived, &derivedLength) != 1 || derivedLength != 32 || memcmp(derived, pub, 32) != 0) {
		EVP_PKEY_free(key);
		return NULL;
	}
	return key;
}

static bool ParsePrivateSection(const std::string& section, EVP_PKEY** key, std::string* error) {
	SshReader reader = { (const unsigned char*)section.data(), section.size() };
	uint32_t  first = 0;
	uint32_t  second = 0;
	if (!reader.ReadUint32(&first) || !reader.ReadUint32(&second) || first != second) {
		*error = "wrong password or damaged key";
		return false;
	}

	std::string algorithm;
	if (!reader.ReadText(&algorithm)) {
		*error = "damaged key";
		return false;
	}
	EVP_PKEY* parsed = NULL;
	if (algorithm == "ssh-ed25519")
		parsed = ReadEd25519Key(&reader);
	else if (algorithm == "ssh-rsa")
		parsed = ReadRsaKey(&reader);
	else if (algorithm == "ecdsa-sha2-nistp256" || algorithm == "ecdsa-sha2-nistp384")
		parsed = ReadEcKey(&reader, algorithm);
	else {
		*error = "unsupported key type " + algorithm;
		return false;
	}
	if (!parsed) {
		ERR_clear_error();
		*error = "damaged key";
		return false;
	}

	std::string comment;
	bool padded = reader.ReadText(&comment);
	for (unsigned char expected = 1; padded && reader.remaining > 0; expected++) {
		padded = reader.data[0] == expected;
		reader.data++;
		reader.remaining--;
	}
	if (!padded) {
		EVP_PKEY_free(parsed);
		*error = "damaged key";
		return false;
	}
	*key = parsed;
	return true;
}

EVP_PKEY* CertificateSshReadPrivateKey(const char* text, size_t length, const char* password, size_t passwordLength, std::string* error) {
	std::string input(text, length);
	size_t begin = input.find(SSH_PRIVATE_BEGIN);
	size_t end = input.find(SSH_PRIVATE_END);
	if (begin == std::string::npos || end == std::string::npos || end < begin) {
		*error = "damaged key";
		return NULL;
	}
	begin += sizeof(SSH_PRIVATE_BEGIN) - 1;

	std::string file;
	if (!DecodeBase64(input.data() + begin, input.data() + end, &file)) {
		*error = "damaged key";
		return NULL;
	}

	size_t magicLength = sizeof(SSH_AUTH_MAGIC);
	if (file.size() < magicLength || memcmp(file.data(), SSH_AUTH_MAGIC, magicLength) != 0) {
		*error = "damaged key";
		return NULL;
	}

	SshReader   reader = { (const unsigned char*)file.data() + magicLength, file.size() - magicLength };
	std::string cipherName;
	std::string kdfName;
	const unsigned char* kdfOptions = NULL;
	size_t       kdfOptionsLength = 0;
	uint32_t     keyCount = 0;
	const unsigned char* publicBlob = NULL;
	size_t       publicBlobLength = 0;
	const unsigned char* sectionBytes = NULL;
	size_t       sectionLength = 0;
	if (!reader.ReadText(&cipherName) || !reader.ReadText(&kdfName) || !reader.ReadBytes(&kdfOptions, &kdfOptionsLength)
		|| !reader.ReadUint32(&keyCount) || !reader.ReadBytes(&publicBlob, &publicBlobLength)
		|| !reader.ReadBytes(&sectionBytes, &sectionLength)) {
		*error = "damaged key";
		return NULL;
	}
	if (keyCount != 1) {
		*error = "files with more than one key are not supported";
		return NULL;
	}

	std::string section((const char*)sectionBytes, sectionLength);
	if (cipherName != "none") {
		if (cipherName != "aes256-ctr" || kdfName != "bcrypt") {
			*error = "unsupported encryption " + cipherName + " with " + kdfName;
			return NULL;
		}
		if (!password) {
			*error = "the key is encrypted, a password is needed";
			return NULL;
		}

		SshReader options = { kdfOptions, kdfOptionsLength };
		const unsigned char* salt = NULL;
		size_t   saltLength = 0;
		uint32_t rounds = 0;
		if (!options.ReadBytes(&salt, &saltLength) || !options.ReadUint32(&rounds) || rounds < 1 || rounds > 1024) {
			*error = "damaged key";
			return NULL;
		}
		if (section.size() % 16 != 0) {
			*error = "damaged key";
			return NULL;
		}
		unsigned char material[SSH_AES_KEY + SSH_AES_IV];
		std::string   decrypted;
		if (!CertificateBcryptPbkdf((const unsigned char*)password, passwordLength, salt, saltLength, material, sizeof(material), rounds)
			|| !ApplyAesCtr(material, section, &decrypted)) {
			*error = "could not decrypt the key";
			return NULL;
		}
		section = decrypted;
	} else if (kdfName != "none") {
		*error = "damaged key";
		return NULL;
	}

	EVP_PKEY* key = NULL;
	if (!ParsePrivateSection(section, &key, error))
		return NULL;
	return key;
}

// Lua

int PrivateKey_ToOpenSsh(lua_State* L) {
	LuaPrivateKey* userdata       = luaL_checkprivatekey(L, 1);
	size_t         passwordLength = 0;
	const char*    password       = CertificateOptionalPassword(L, 2, &passwordLength);

	std::string text;
	std::string error;
	if (!CertificateSshWritePrivateKey(userdata->key, password, passwordLength, &text, &error)) {
		lua_pushnil(L);
		lua_pushfstring(L, "PrivateKey:ToOpenSsh: %s", error.c_str());
		return 2;
	}
	lua_pushlstring(L, text.data(), text.size());
	return 1;
}

int PrivateKey_GetPublicSsh(lua_State* L) {
	LuaPrivateKey* userdata = luaL_checkprivatekey(L, 1);

	std::string blob;
	std::string algorithm;
	std::string error;
	if (!CertificateSshPublicBlob(userdata->key, &blob, &algorithm, &error)) {
		lua_pushnil(L);
		lua_pushfstring(L, "PrivateKey:GetPublicSsh: %s", error.c_str());
		return 2;
	}
	std::string line = algorithm + " " + CertificateSshBase64(blob, true);
	lua_pushlstring(L, line.data(), line.size());
	return 1;
}

int PrivateKey_GetFingerprint(lua_State* L) {
	LuaPrivateKey* userdata = luaL_checkprivatekey(L, 1);

	std::string blob;
	std::string algorithm;
	std::string error;
	if (!CertificateSshPublicBlob(userdata->key, &blob, &algorithm, &error)) {
		lua_pushnil(L);
		lua_pushfstring(L, "PrivateKey:GetFingerprint: %s", error.c_str());
		return 2;
	}
	unsigned char digest[EVP_MAX_MD_SIZE];
	unsigned int  digestLength = 0;
	if (EVP_Digest(blob.data(), blob.size(), digest, &digestLength, EVP_sha256(), NULL) != 1)
		return CertificatePushError(L, "PrivateKey:GetFingerprint: hashing failed");
	std::string fingerprint = "SHA256:" + CertificateSshBase64(std::string((const char*)digest, digestLength), false);
	lua_pushlstring(L, fingerprint.data(), fingerprint.size());
	return 1;
}
