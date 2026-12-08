#include "certificate/LuaCertificate.h"
#include <openssl/asn1.h>
#include <openssl/bio.h>
#include <openssl/bn.h>
#include <openssl/err.h>
#include <openssl/pem.h>
#include <openssl/x509v3.h>
#include <string.h>
#include <string>
#include <vector>

#define MAX_DAYS            36500
#define DEFAULT_DAYS        365
#define SERIAL_BITS         128

typedef struct NamedValue {
	const char* name;
	int         value;
} NamedValue;

static const NamedValue keyUsageBits[] = {
	{ "digitalSignature",   0 },
	{ "nonRepudiation",     1 },
	{ "keyEncipherment",    2 },
	{ "dataEncipherment",   3 },
	{ "keyAgreement",       4 },
	{ "keyCertSign",        5 },
	{ "cRLSign",            6 },
	{ "encipherOnly",       7 },
	{ "decipherOnly",       8 },
	{ NULL, 0 }
};

static const NamedValue extendedKeyUsageNids[] = {
	{ "serverAuth",      NID_server_auth   },
	{ "clientAuth",      NID_client_auth   },
	{ "codeSigning",     NID_code_sign     },
	{ "emailProtection", NID_email_protect },
	{ "timeStamping",    NID_time_stamp    },
	{ "ocspSigning",     NID_OCSP_sign     },
	{ NULL, 0 }
};

typedef enum ListKind {
	LIST_ANY,
	LIST_KEY_USAGE,
	LIST_EXTENDED_KEY_USAGE,
	LIST_IP_ADDRESS
} ListKind;

static const NamedValue* FindNamedValue(const NamedValue* table, const char* name) {
	for (const NamedValue* entry = table; entry->name; entry++) {
		if (strcmp(entry->name, name) == 0)
			return entry;
	}
	return NULL;
}

typedef struct BuildOptions {
	std::string              commonName;
	std::vector<std::string> dnsNames;
	std::vector<std::string> ipAddresses;
	std::vector<std::string> keyUsage;
	std::vector<std::string> extendedKeyUsage;
	bool                     hasKeyUsage;
	bool                     hasExtendedKeyUsage;
	bool                     isCa;
	int                      days;
} BuildOptions;

// Option reading

// Raises on a bad value. Holds no allocation while it can raise, so it runs before anything is built.
static void CheckList(lua_State* L, int tableIdx, const char* function, const char* key, ListKind kind) {
	lua_getfield(L, tableIdx, key);
	if (lua_isnil(L, -1)) {
		lua_pop(L, 1);
		return;
	}
	if (!lua_istable(L, -1))
		luaL_error(L, "Certificate.%s: %s must be an array of strings", function, key);

	lua_Integer count = (lua_Integer)lua_rawlen(L, -1);
	for (lua_Integer i = 1; i <= count; i++) {
		lua_rawgeti(L, -1, i);
		if (lua_type(L, -1) != LUA_TSTRING || lua_rawlen(L, -1) == 0)
			luaL_error(L, "Certificate.%s: %s must be an array of strings", function, key);
		const char* item = lua_tostring(L, -1);
		if (kind == LIST_KEY_USAGE && !FindNamedValue(keyUsageBits, item))
			luaL_error(L, "Certificate.%s: unknown KeyUsage \"%s\"", function, item);
		if (kind == LIST_EXTENDED_KEY_USAGE && !FindNamedValue(extendedKeyUsageNids, item))
			luaL_error(L, "Certificate.%s: unknown ExtendedKeyUsage \"%s\"", function, item);
		if (kind == LIST_IP_ADDRESS) {
			ASN1_OCTET_STRING* parsed = a2i_IPADDRESS(item);
			if (!parsed)
				luaL_error(L, "Certificate.%s: \"%s\" is not an IP address", function, item);
			ASN1_OCTET_STRING_free(parsed);
		}
		lua_pop(L, 1);
	}
	lua_pop(L, 1);
}

static void CheckBuildOptions(lua_State* L, int tableIdx, const char* function, bool commonNameRequired) {
	luaL_checktype(L, tableIdx, LUA_TTABLE);

	lua_getfield(L, tableIdx, "CommonName");
	if (lua_isnil(L, -1)) {
		if (commonNameRequired)
			luaL_error(L, "Certificate.%s: CommonName is required", function);
	} else if (lua_type(L, -1) != LUA_TSTRING || lua_rawlen(L, -1) == 0) {
		luaL_error(L, "Certificate.%s: CommonName must be a non-empty string", function);
	}
	lua_pop(L, 1);

	lua_getfield(L, tableIdx, "IsCa");
	if (!lua_isnil(L, -1) && !lua_isboolean(L, -1))
		luaL_error(L, "Certificate.%s: IsCa must be a boolean", function);
	lua_pop(L, 1);

	lua_Integer days = CertificateOptionInteger(L, tableIdx, function, "Days", DEFAULT_DAYS);
	if (days < 1 || days > MAX_DAYS)
		luaL_error(L, "Certificate.%s: Days must be between 1 and %d", function, MAX_DAYS);

	CheckList(L, tableIdx, function, "DnsNames", LIST_ANY);
	CheckList(L, tableIdx, function, "IpAddresses", LIST_IP_ADDRESS);
	CheckList(L, tableIdx, function, "KeyUsage", LIST_KEY_USAGE);
	CheckList(L, tableIdx, function, "ExtendedKeyUsage", LIST_EXTENDED_KEY_USAGE);
}

static bool ReadList(lua_State* L, int tableIdx, const char* key, std::vector<std::string>* out) {
	lua_getfield(L, tableIdx, key);
	bool present = lua_istable(L, -1);
	if (present) {
		lua_Integer count = (lua_Integer)lua_rawlen(L, -1);
		for (lua_Integer i = 1; i <= count; i++) {
			lua_rawgeti(L, -1, i);
			out->push_back(lua_tostring(L, -1));
			lua_pop(L, 1);
		}
	}
	lua_pop(L, 1);
	return present;
}

// Only after CheckBuildOptions, so nothing here raises.
static void ReadBuildOptions(lua_State* L, int tableIdx, BuildOptions* options) {
	lua_getfield(L, tableIdx, "CommonName");
	if (lua_isstring(L, -1))
		options->commonName = lua_tostring(L, -1);
	lua_pop(L, 1);

	lua_getfield(L, tableIdx, "IsCa");
	options->isCa = lua_toboolean(L, -1) != 0;
	lua_pop(L, 1);

	lua_getfield(L, tableIdx, "Days");
	options->days = lua_isnil(L, -1) ? DEFAULT_DAYS : (int)lua_tointeger(L, -1);
	lua_pop(L, 1);

	ReadList(L, tableIdx, "DnsNames", &options->dnsNames);
	ReadList(L, tableIdx, "IpAddresses", &options->ipAddresses);
	options->hasKeyUsage         = ReadList(L, tableIdx, "KeyUsage", &options->keyUsage);
	options->hasExtendedKeyUsage = ReadList(L, tableIdx, "ExtendedKeyUsage", &options->extendedKeyUsage);
}

// Building

static bool AddCommonName(X509_NAME* name, const std::string& commonName) {
	return X509_NAME_add_entry_by_txt(
		name, "CN", MBSTRING_UTF8, (const unsigned char*)commonName.data(), (int)commonName.size(), -1, 0) == 1;
}

// NULL, with *ok true, when there are no names.
static GENERAL_NAMES* BuildAltNames(const BuildOptions& options, bool* ok) {
	*ok = true;
	if (options.dnsNames.empty() && options.ipAddresses.empty())
		return NULL;

	GENERAL_NAMES* names = sk_GENERAL_NAME_new_null();
	if (!names) {
		*ok = false;
		return NULL;
	}
	for (size_t i = 0; i < options.dnsNames.size() + options.ipAddresses.size(); i++) {
		bool          isDns = i < options.dnsNames.size();
		GENERAL_NAME* name  = GENERAL_NAME_new();
		ASN1_STRING*  value = NULL;
		if (isDns) {
			const std::string& dns = options.dnsNames[i];
			value = ASN1_IA5STRING_new();
			if (value && ASN1_STRING_set(value, dns.data(), (int)dns.size()) != 1) {
				ASN1_STRING_free(value);
				value = NULL;
			}
		} else {
			value = a2i_IPADDRESS(options.ipAddresses[i - options.dnsNames.size()].c_str());
		}
		if (!name || !value) {
			GENERAL_NAME_free(name);
			ASN1_STRING_free(value);
			GENERAL_NAMES_free(names);
			*ok = false;
			return NULL;
		}
		GENERAL_NAME_set0_value(name, isDns ? GEN_DNS : GEN_IPADD, value);
		if (!sk_GENERAL_NAME_push(names, name)) {
			GENERAL_NAME_free(name);
			GENERAL_NAMES_free(names);
			*ok = false;
			return NULL;
		}
	}
	return names;
}

static const char* const defaultCaKeyUsage[]      = { "keyCertSign", "cRLSign", NULL };
static const char* const defaultLeafKeyUsage[]    = { "digitalSignature", NULL };
static const char* const defaultLeafRsaKeyUsage[] = { "digitalSignature", "keyEncipherment", NULL };
static const char* const defaultLeafExtendedKeyUsage[] = { "serverAuth", "clientAuth", NULL };

static std::vector<std::string> FromArray(const char* const* names) {
	std::vector<std::string> list;
	for (; *names; names++)
		list.push_back(*names);
	return list;
}

static bool AddBasicConstraints(X509* cert, bool isCa) {
	BASIC_CONSTRAINTS* constraints = BASIC_CONSTRAINTS_new();
	if (!constraints)
		return false;
	constraints->ca = isCa ? 0xff : 0;
	bool ok = X509_add1_ext_i2d(cert, NID_basic_constraints, constraints, 1, X509V3_ADD_DEFAULT) == 1;
	BASIC_CONSTRAINTS_free(constraints);
	return ok;
}

static bool AddKeyUsage(X509* cert, const std::vector<std::string>& names) {
	ASN1_BIT_STRING* bits = ASN1_BIT_STRING_new();
	if (!bits)
		return false;
	bool ok = true;
	for (size_t i = 0; ok && i < names.size(); i++)
		ok = ASN1_BIT_STRING_set_bit(bits, FindNamedValue(keyUsageBits, names[i].c_str())->value, 1) == 1;
	ok = ok && X509_add1_ext_i2d(cert, NID_key_usage, bits, 1, X509V3_ADD_DEFAULT) == 1;
	ASN1_BIT_STRING_free(bits);
	return ok;
}

static bool AddExtendedKeyUsage(X509* cert, const std::vector<std::string>& names) {
	EXTENDED_KEY_USAGE* usages = sk_ASN1_OBJECT_new_null();
	if (!usages)
		return false;
	bool ok = true;
	for (size_t i = 0; ok && i < names.size(); i++) {
		ASN1_OBJECT* object = OBJ_nid2obj(FindNamedValue(extendedKeyUsageNids, names[i].c_str())->value);
		ok = object && sk_ASN1_OBJECT_push(usages, object) > 0;
	}
	ok = ok && X509_add1_ext_i2d(cert, NID_ext_key_usage, usages, 0, X509V3_ADD_DEFAULT) == 1;
	sk_ASN1_OBJECT_free(usages);
	return ok;
}

// "hash" and "keyid" are fixed keywords of the key identifier extensions; no caller text reaches them.
static bool AddKeyIdentifiers(X509* cert, X509* issuer) {
	X509V3_CTX context;
	X509V3_set_ctx(&context, issuer, cert, NULL, NULL, 0);

	X509_EXTENSION* subjectId = X509V3_EXT_conf_nid(NULL, &context, NID_subject_key_identifier, "hash");
	if (!subjectId)
		return false;
	bool ok = X509_add_ext(cert, subjectId, -1) == 1;
	X509_EXTENSION_free(subjectId);
	if (!ok)
		return false;

	// A self-signed certificate is its own issuer, which needs the subject key identifier just added.
	X509_EXTENSION* authorityId = X509V3_EXT_conf_nid(NULL, &context, NID_authority_key_identifier, "keyid");
	if (!authorityId) {
		ERR_clear_error();
		return true;
	}
	ok = X509_add_ext(cert, authorityId, -1) == 1;
	X509_EXTENSION_free(authorityId);
	return ok;
}

static bool AddExtensions(X509* cert, X509* issuer, const BuildOptions& options, X509_EXTENSION* altNames, bool rsaSubject) {
	if (!AddBasicConstraints(cert, options.isCa))
		return false;

	std::vector<std::string> keyUsage = options.hasKeyUsage
		? options.keyUsage
		: FromArray(options.isCa ? defaultCaKeyUsage : (rsaSubject ? defaultLeafRsaKeyUsage : defaultLeafKeyUsage));
	if (!keyUsage.empty() && !AddKeyUsage(cert, keyUsage))
		return false;

	std::vector<std::string> extendedKeyUsage = options.hasExtendedKeyUsage
		? options.extendedKeyUsage
		: (options.isCa ? std::vector<std::string>() : FromArray(defaultLeafExtendedKeyUsage));
	if (!extendedKeyUsage.empty() && !AddExtendedKeyUsage(cert, extendedKeyUsage))
		return false;

	if (altNames && X509_add_ext(cert, altNames, -1) != 1)
		return false;
	return AddKeyIdentifiers(cert, issuer);
}

static X509* NewCertificate(X509_NAME* subject, X509_NAME* issuer, EVP_PKEY* publicKey, int days) {
	X509*   cert   = X509_new();
	BIGNUM* serial = BN_new();
	bool    ok     = cert && serial
		&& X509_set_version(cert, 2) == 1
		&& BN_rand(serial, SERIAL_BITS, BN_RAND_TOP_ONE, BN_RAND_BOTTOM_ANY) == 1
		&& BN_to_ASN1_INTEGER(serial, X509_get_serialNumber(cert)) != NULL
		&& X509_gmtime_adj(X509_getm_notBefore(cert), 0) != NULL
		&& X509_time_adj_ex(X509_getm_notAfter(cert), days, 0, NULL) != NULL
		&& X509_set_subject_name(cert, subject) == 1
		&& X509_set_issuer_name(cert, issuer) == 1
		&& X509_set_pubkey(cert, publicKey) == 1;
	BN_free(serial);
	if (!ok) {
		X509_free(cert);
		return NULL;
	}
	return cert;
}

// Ed25519 signs without a separate digest.
static const EVP_MD* SigningDigest(EVP_PKEY* key) {
	return EVP_PKEY_get_base_id(key) == EVP_PKEY_ED25519 ? NULL : EVP_sha256();
}

static X509_EXTENSION* AltNamesExtension(const BuildOptions& options, bool* ok) {
	GENERAL_NAMES* names = BuildAltNames(options, ok);
	if (!names)
		return NULL;
	X509_EXTENSION* extension = X509V3_EXT_i2d(NID_subject_alt_name, 0, names);
	GENERAL_NAMES_free(names);
	*ok = extension != NULL;
	return extension;
}

// Lua

int Certificate_SelfSign(lua_State* L) {
	LuaPrivateKey* key = luaL_checkprivatekey(L, 1);
	CheckBuildOptions(L, 2, "SelfSign", true);

	BuildOptions options = {};
	ReadBuildOptions(L, 2, &options);

	bool            namesOk   = true;
	X509_EXTENSION* altNames  = AltNamesExtension(options, &namesOk);
	X509_NAME*      name      = X509_NAME_new();
	X509*           cert      = NULL;
	bool            ok        = namesOk && name && AddCommonName(name, options.commonName);
	if (ok)
		cert = NewCertificate(name, name, key->key, options.days);
	ok = ok && cert
		&& AddExtensions(cert, cert, options, altNames, EVP_PKEY_get_base_id(key->key) == EVP_PKEY_RSA)
		&& X509_sign(cert, key->key, SigningDigest(key->key)) > 0;
	X509_EXTENSION_free(altNames);
	X509_NAME_free(name);

	if (!ok) {
		X509_free(cert);
		return CertificatePushError(L, "Certificate.SelfSign: could not create the certificate");
	}
	lua_pushcertificate(L, cert);
	return 1;
}

int Certificate_CreateRequest(lua_State* L) {
	LuaPrivateKey* key = luaL_checkprivatekey(L, 1);
	CheckBuildOptions(L, 2, "CreateRequest", true);

	BuildOptions options = {};
	ReadBuildOptions(L, 2, &options);

	bool       namesOk = true;
	GENERAL_NAMES* names = BuildAltNames(options, &namesOk);
	X509_REQ*  request = X509_REQ_new();
	X509_NAME* name    = X509_NAME_new();
	STACK_OF(X509_EXTENSION)* extensions = NULL;
	bool ok = namesOk && request && name
		&& AddCommonName(name, options.commonName)
		&& X509_REQ_set_version(request, 0) == 1
		&& X509_REQ_set_subject_name(request, name) == 1
		&& X509_REQ_set_pubkey(request, key->key) == 1;
	if (ok && names) {
		ok = X509V3_add1_i2d(&extensions, NID_subject_alt_name, names, 0, X509V3_ADD_DEFAULT) == 1
			&& X509_REQ_add_extensions(request, extensions) == 1;
	}
	ok = ok && X509_REQ_sign(request, key->key, SigningDigest(key->key)) > 0;

	BIO* bio = ok ? BIO_new(BIO_s_mem()) : NULL;
	ok = ok && bio && PEM_write_bio_X509_REQ(bio, request) == 1;

	sk_X509_EXTENSION_pop_free(extensions, X509_EXTENSION_free);
	GENERAL_NAMES_free(names);
	X509_NAME_free(name);
	X509_REQ_free(request);

	if (!ok) {
		BIO_free(bio);
		return CertificatePushError(L, "Certificate.CreateRequest: could not create the request");
	}
	CertificatePushBio(L, bio);
	return 1;
}

static X509_EXTENSION* RequestedAltNames(X509_REQ* request) {
	STACK_OF(X509_EXTENSION)* requested = X509_REQ_get_extensions(request);
	if (!requested)
		return NULL;
	X509_EXTENSION* copy  = NULL;
	int             index = X509v3_get_ext_by_NID(requested, NID_subject_alt_name, -1);
	if (index >= 0)
		copy = X509_EXTENSION_dup(X509v3_get_ext(requested, index));
	sk_X509_EXTENSION_pop_free(requested, X509_EXTENSION_free);
	return copy;
}

int Certificate_Sign(lua_State* L) {
	size_t          csrLength = 0;
	const char*     csrText   = luaL_checklstring(L, 1, &csrLength);
	LuaCertificate* ca        = luaL_checkcertificate(L, 2);
	LuaPrivateKey*  caKey     = luaL_checkprivatekey(L, 3);
	if (lua_isnoneornil(L, 4))
		lua_newtable(L);
	else
		lua_pushvalue(L, 4);
	CheckBuildOptions(L, lua_gettop(L), "Sign", false);

	BuildOptions options = {};
	ReadBuildOptions(L, lua_gettop(L), &options);

	if (X509_check_ca(ca->cert) != 1)
		return CertificatePushError(L, "Certificate.Sign: the CA certificate is not a CA");
	if (X509_check_private_key(ca->cert, caKey->key) != 1) {
		ERR_clear_error();
		return CertificatePushError(L, "Certificate.Sign: the CA key does not match the CA certificate");
	}

	BIO*      bio     = BIO_new_mem_buf(csrText, (int)csrLength);
	X509_REQ* request = bio ? PEM_read_bio_X509_REQ(bio, NULL, NULL, NULL) : NULL;
	BIO_free(bio);
	if (!request)
		return CertificatePushError(L, "Certificate.Sign: not a certificate request");

	EVP_PKEY* subjectKey = X509_REQ_get0_pubkey(request);
	if (!subjectKey || X509_REQ_verify(request, subjectKey) != 1 || !CertificateKeyTypeName(subjectKey)) {
		X509_REQ_free(request);
		return CertificatePushError(L, "Certificate.Sign: the request signature is not valid");
	}

	X509_EXTENSION* altNames = RequestedAltNames(request);
	X509*           cert     = NewCertificate(
		X509_REQ_get_subject_name(request), X509_get_subject_name(ca->cert), subjectKey, options.days);
	bool ok = cert
		&& AddExtensions(cert, ca->cert, options, altNames, EVP_PKEY_get_base_id(subjectKey) == EVP_PKEY_RSA)
		&& X509_sign(cert, caKey->key, SigningDigest(caKey->key)) > 0;
	X509_EXTENSION_free(altNames);
	X509_REQ_free(request);

	if (!ok) {
		X509_free(cert);
		return CertificatePushError(L, "Certificate.Sign: could not create the certificate");
	}
	lua_pushcertificate(L, cert);
	return 1;
}
