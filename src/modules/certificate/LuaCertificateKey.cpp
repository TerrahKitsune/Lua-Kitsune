#include "certificate/LuaCertificate.h"
#include "certificate/LuaCertificateSsh.h"
#include <openssl/bio.h>
#include <openssl/err.h>
#include <openssl/pem.h>
#include <string.h>

// Generation

int Certificate_GenerateKey(lua_State* L) {
	const char* type  = "ec";
	const char* curve = "P-256";
	lua_Integer bits  = 3072;
	if (!lua_isnoneornil(L, 1)) {
		luaL_checktype(L, 1, LUA_TTABLE);
		type  = CertificateOptionString(L, 1, "GenerateKey", "Type", type);
		curve = CertificateOptionString(L, 1, "GenerateKey", "Curve", curve);
		bits  = CertificateOptionInteger(L, 1, "GenerateKey", "Bits", bits);
	}

	EVP_PKEY* key = NULL;
	if (strcmp(type, "ec") == 0) {
		if (strcmp(curve, "P-256") != 0 && strcmp(curve, "P-384") != 0)
			return luaL_error(L, "Certificate.GenerateKey: Curve must be \"P-256\" or \"P-384\"");
		key = EVP_PKEY_Q_keygen(NULL, NULL, "EC", curve);
	} else if (strcmp(type, "rsa") == 0) {
		if (bits != 2048 && bits != 3072 && bits != 4096)
			return luaL_error(L, "Certificate.GenerateKey: Bits must be 2048, 3072 or 4096");
		key = EVP_PKEY_Q_keygen(NULL, NULL, "RSA", (size_t)bits);
	} else if (strcmp(type, "ed25519") == 0) {
		key = EVP_PKEY_Q_keygen(NULL, NULL, "ED25519");
	} else {
		return luaL_error(L, "Certificate.GenerateKey: Type must be \"ec\", \"rsa\" or \"ed25519\"");
	}

	if (!key)
		return CertificatePushError(L, "Certificate.GenerateKey: key generation failed");
	lua_pushprivatekey(L, key);
	return 1;
}

// Loading

typedef struct PasswordSource {
	const char* password;
	size_t      length;
} PasswordSource;

// Without a password OpenSSL would prompt on the terminal; refusing makes the read fail instead.
static int PasswordCallback(char* buffer, int size, int writing, void* userdata) {
	(void)writing;
	PasswordSource* source = (PasswordSource*)userdata;
	if (!source->password || source->length > (size_t)size)
		return 0;
	memcpy(buffer, source->password, source->length);
	return (int)source->length;
}

static bool IsEncryptedPem(const char* text) {
	return strstr(text, "ENCRYPTED") != NULL;
}

int Certificate_LoadKey(lua_State* L) {
	size_t      length = 0;
	const char* text   = luaL_checklstring(L, 1, &length);
	size_t      passwordLength = 0;
	const char* password = CertificateOptionalPassword(L, 2, &passwordLength);

	if (strstr(text, "BEGIN OPENSSH PRIVATE KEY") != NULL) {
		std::string error;
		EVP_PKEY*   sshKey = CertificateSshReadPrivateKey(text, length, password, passwordLength, &error);
		if (!sshKey) {
			std::string message = "Certificate.LoadKey: " + error;
			return CertificatePushError(L, message.c_str());
		}
		lua_pushprivatekey(L, sshKey);
		return 1;
	}

	bool encrypted = IsEncryptedPem(text);
	if (encrypted && !password)
		return CertificatePushError(L, "Certificate.LoadKey: the key is encrypted, a password is needed");

	BIO* bio = BIO_new_mem_buf(text, (int)length);
	if (!bio)
		return CertificatePushError(L, "Certificate.LoadKey: out of memory");
	PasswordSource source = { password, passwordLength };
	EVP_PKEY* key = PEM_read_bio_PrivateKey(bio, NULL, PasswordCallback, &source);
	BIO_free(bio);

	if (!key)
		return CertificatePushError(L, encrypted ? "Certificate.LoadKey: wrong password or damaged key" : "Certificate.LoadKey: not a private key");
	if (!CertificateKeyTypeName(key)) {
		EVP_PKEY_free(key);
		return CertificatePushError(L, "Certificate.LoadKey: only RSA, EC and Ed25519 keys are supported");
	}
	lua_pushprivatekey(L, key);
	return 1;
}

// PrivateKey methods

int PrivateKey_GetType(lua_State* L) {
	LuaPrivateKey* userdata = luaL_checkprivatekey(L, 1);
	lua_pushstring(L, CertificateKeyTypeName(userdata->key));
	return 1;
}

int PrivateKey_GetBits(lua_State* L) {
	LuaPrivateKey* userdata = luaL_checkprivatekey(L, 1);
	lua_pushinteger(L, EVP_PKEY_get_bits(userdata->key));
	return 1;
}

int PrivateKey_ToPem(lua_State* L) {
	LuaPrivateKey* userdata       = luaL_checkprivatekey(L, 1);
	size_t         passwordLength = 0;
	const char*    password       = CertificateOptionalPassword(L, 2, &passwordLength);

	BIO* bio = BIO_new(BIO_s_mem());
	if (!bio)
		return CertificatePushError(L, "PrivateKey:ToPem: out of memory");
	int written = PEM_write_bio_PKCS8PrivateKey(
		bio, userdata->key, password ? EVP_aes_256_cbc() : NULL, password, (int)passwordLength, NULL, NULL);
	if (written != 1) {
		BIO_free(bio);
		return CertificatePushError(L, "PrivateKey:ToPem: encoding failed");
	}
	CertificatePushBio(L, bio);
	return 1;
}

int PrivateKey_GetPublicPem(lua_State* L) {
	LuaPrivateKey* userdata = luaL_checkprivatekey(L, 1);

	BIO* bio = BIO_new(BIO_s_mem());
	if (!bio)
		return CertificatePushError(L, "PrivateKey:GetPublicPem: out of memory");
	if (PEM_write_bio_PUBKEY(bio, userdata->key) != 1) {
		BIO_free(bio);
		return CertificatePushError(L, "PrivateKey:GetPublicPem: encoding failed");
	}
	CertificatePushBio(L, bio);
	return 1;
}
