#include "certificate/LuaCertificate.h"
#include "datetime/LuaDateTime.h"
#include <openssl/asn1.h>
#include <openssl/bio.h>
#include <openssl/bn.h>
#include <openssl/err.h>
#include <openssl/pem.h>
#include <openssl/x509v3.h>
#include <stdio.h>
#include <string>

// Loading

int Certificate_Load(lua_State* L) {
	size_t      length = 0;
	const char* text   = luaL_checklstring(L, 1, &length);

	BIO* bio = BIO_new_mem_buf(text, (int)length);
	if (!bio)
		return CertificatePushError(L, "Certificate.Load: out of memory");
	X509* cert = PEM_read_bio_X509(bio, NULL, NULL, NULL);
	BIO_free(bio);

	if (!cert)
		return CertificatePushError(L, "Certificate.Load: not a certificate");
	if (!CertificateKeyTypeName(X509_get0_pubkey(cert))) {
		X509_free(cert);
		return CertificatePushError(L, "Certificate.Load: only RSA, EC and Ed25519 certificates are supported");
	}
	lua_pushcertificate(L, cert);
	return 1;
}

int Certificate_ToPem(lua_State* L) {
	LuaCertificate* userdata = luaL_checkcertificate(L, 1);

	BIO* bio = BIO_new(BIO_s_mem());
	if (!bio)
		return CertificatePushError(L, "Certificate:ToPem: out of memory");
	if (PEM_write_bio_X509(bio, userdata->cert) != 1) {
		BIO_free(bio);
		return CertificatePushError(L, "Certificate:ToPem: encoding failed");
	}
	CertificatePushBio(L, bio);
	return 1;
}

// Inspection

static int PushName(lua_State* L, X509_NAME* name, const char* method) {
	BIO* bio = BIO_new(BIO_s_mem());
	if (!bio)
		return CertificatePushError(L, method);
	if (X509_NAME_print_ex(bio, name, 0, XN_FLAG_RFC2253) < 0) {
		BIO_free(bio);
		return CertificatePushError(L, method);
	}
	CertificatePushBio(L, bio);
	return 1;
}

int Certificate_GetSubject(lua_State* L) {
	LuaCertificate* userdata = luaL_checkcertificate(L, 1);
	return PushName(L, X509_get_subject_name(userdata->cert), "Certificate:GetSubject: out of memory");
}

int Certificate_GetIssuer(lua_State* L) {
	LuaCertificate* userdata = luaL_checkcertificate(L, 1);
	return PushName(L, X509_get_issuer_name(userdata->cert), "Certificate:GetIssuer: out of memory");
}

// Seconds since 1970-01-01 UTC, measured against an epoch ASN1_TIME so no struct tm is needed.
static bool Asn1TimeToUnix(const ASN1_TIME* time, int64_t* seconds) {
	ASN1_TIME* epoch = ASN1_TIME_set(NULL, 0);
	if (!epoch)
		return false;
	int  days = 0;
	int  secs = 0;
	bool ok   = ASN1_TIME_diff(&days, &secs, epoch, time) == 1;
	ASN1_TIME_free(epoch);
	if (ok)
		*seconds = (int64_t)days * 86400 + secs;
	return ok;
}

static int PushTime(lua_State* L, const ASN1_TIME* time, const char* method) {
	int64_t seconds = 0;
	if (!Asn1TimeToUnix(time, &seconds))
		return CertificatePushError(L, method);
	LuaDateTime* result = lua_pushdatetime(L);
	result->ticks = DT_UNIX_EPOCH_TICKS + seconds * DT_TICKS_PER_SECOND;
	result->offsetMinutes = 0;
	return 1;
}

int Certificate_GetNotBefore(lua_State* L) {
	LuaCertificate* userdata = luaL_checkcertificate(L, 1);
	return PushTime(L, X509_get0_notBefore(userdata->cert), "Certificate:GetNotBefore: unreadable date");
}

int Certificate_GetNotAfter(lua_State* L) {
	LuaCertificate* userdata = luaL_checkcertificate(L, 1);
	return PushTime(L, X509_get0_notAfter(userdata->cert), "Certificate:GetNotAfter: unreadable date");
}

int Certificate_GetSerial(lua_State* L) {
	LuaCertificate* userdata = luaL_checkcertificate(L, 1);
	BIGNUM* serial = ASN1_INTEGER_to_BN(X509_get0_serialNumber(userdata->cert), NULL);
	if (!serial)
		return CertificatePushError(L, "Certificate:GetSerial: unreadable serial");
	char* hex = BN_bn2hex(serial);
	BN_free(serial);
	if (!hex)
		return CertificatePushError(L, "Certificate:GetSerial: out of memory");
	lua_pushstring(L, hex);
	OPENSSL_free(hex);
	return 1;
}

int Certificate_GetFingerprint(lua_State* L) {
	LuaCertificate* userdata = luaL_checkcertificate(L, 1);
	unsigned char   digest[EVP_MAX_MD_SIZE];
	unsigned int    length = 0;
	if (X509_digest(userdata->cert, EVP_sha256(), digest, &length) != 1)
		return CertificatePushError(L, "Certificate:GetFingerprint: hashing failed");

	std::string text;
	for (unsigned int i = 0; i < length; i++) {
		char pair[4];
		snprintf(pair, sizeof(pair), i == 0 ? "%02X" : ":%02X", digest[i]);
		text += pair;
	}
	lua_pushlstring(L, text.data(), text.size());
	return 1;
}

// Subject alternative names

static std::string FormatIpAddress(const unsigned char* bytes, int length) {
	char buffer[64];
	if (length == 4) {
		snprintf(buffer, sizeof(buffer), "%u.%u.%u.%u", bytes[0], bytes[1], bytes[2], bytes[3]);
		return buffer;
	}

	unsigned groups[8];
	for (int i = 0; i < 8; i++)
		groups[i] = ((unsigned)bytes[i * 2] << 8) | bytes[i * 2 + 1];

	int bestStart = -1;
	int bestLength = 0;
	for (int i = 0; i < 8;) {
		if (groups[i] != 0) {
			i++;
			continue;
		}
		int run = i;
		while (run < 8 && groups[run] == 0)
			run++;
		if (run - i > bestLength) {
			bestStart  = i;
			bestLength = run - i;
		}
		i = run;
	}
	if (bestLength < 2)
		bestStart = -1;

	std::string text;
	for (int i = 0; i < 8; i++) {
		if (i == bestStart) {
			text += "::";
			i += bestLength - 1;
			continue;
		}
		if (!text.empty() && text.back() != ':')
			text += ':';
		snprintf(buffer, sizeof(buffer), "%x", groups[i]);
		text += buffer;
	}
	return text;
}

static int PushAltNames(lua_State* L, X509* cert, int type) {
	lua_newtable(L);
	GENERAL_NAMES* names = (GENERAL_NAMES*)X509_get_ext_d2i(cert, NID_subject_alt_name, NULL, NULL);
	if (!names)
		return 1;

	lua_Integer count = 0;
	for (int i = 0; i < sk_GENERAL_NAME_num(names); i++) {
		GENERAL_NAME* name = sk_GENERAL_NAME_value(names, i);
		if (name->type != type)
			continue;
		const unsigned char* data   = ASN1_STRING_get0_data(name->d.ia5);
		int                  length = ASN1_STRING_length(name->d.ia5);
		if (type == GEN_DNS) {
			lua_pushlstring(L, (const char*)data, (size_t)length);
		} else if (length == 4 || length == 16) {
			std::string address = FormatIpAddress(data, length);
			lua_pushlstring(L, address.data(), address.size());
		} else {
			continue;
		}
		lua_rawseti(L, -2, ++count);
	}
	GENERAL_NAMES_free(names);
	return 1;
}

int Certificate_GetDnsNames(lua_State* L) {
	LuaCertificate* userdata = luaL_checkcertificate(L, 1);
	return PushAltNames(L, userdata->cert, GEN_DNS);
}

int Certificate_GetIpAddresses(lua_State* L) {
	LuaCertificate* userdata = luaL_checkcertificate(L, 1);
	return PushAltNames(L, userdata->cert, GEN_IPADD);
}

// Checks

int Certificate_IsExpired(lua_State* L) {
	LuaCertificate* userdata = luaL_checkcertificate(L, 1);
	lua_pushboolean(L, X509_cmp_current_time(X509_get0_notAfter(userdata->cert)) < 0);
	return 1;
}

int Certificate_MatchesKey(lua_State* L) {
	LuaCertificate* userdata = luaL_checkcertificate(L, 1);
	LuaPrivateKey*  key      = luaL_checkprivatekey(L, 2);
	int matches = X509_check_private_key(userdata->cert, key->key) == 1;
	ERR_clear_error();
	lua_pushboolean(L, matches);
	return 1;
}

int Certificate_MatchesHost(lua_State* L) {
	LuaCertificate* userdata = luaL_checkcertificate(L, 1);
	size_t          length   = 0;
	const char*     name     = luaL_checklstring(L, 2, &length);

	int result = X509_check_ip_asc(userdata->cert, name, 0);
	if (result == -2)
		result = X509_check_host(userdata->cert, name, length, 0, NULL);
	ERR_clear_error();
	lua_pushboolean(L, result == 1);
	return 1;
}
