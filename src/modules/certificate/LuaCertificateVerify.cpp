#include "certificate/LuaCertificate.h"
#include "datetime/LuaDateTime.h"
#include <openssl/asn1.h>
#include <openssl/err.h>
#include <openssl/x509_vfy.h>
#include <openssl/x509v3.h>
#include <string.h>

typedef enum VerifyPurpose {
	PURPOSE_SERVER,
	PURPOSE_CLIENT,
	PURPOSE_CA
} VerifyPurpose;

// Raises unless the field is an array of Certificate values (and non-empty when required).
static void CheckCertificateList(lua_State* L, int tableIdx, const char* key, bool required) {
	lua_getfield(L, tableIdx, key);
	if (lua_isnil(L, -1)) {
		if (required)
			luaL_error(L, "Certificate:Verify: %s is required", key);
		lua_pop(L, 1);
		return;
	}
	if (!lua_istable(L, -1))
		luaL_error(L, "Certificate:Verify: %s must be an array of Certificate", key);

	lua_Integer count = (lua_Integer)lua_rawlen(L, -1);
	if (required && count == 0)
		luaL_error(L, "Certificate:Verify: %s must not be empty", key);
	for (lua_Integer i = 1; i <= count; i++) {
		lua_rawgeti(L, -1, i);
		if (!lua_iscertificate(L, -1))
			luaL_error(L, "Certificate:Verify: %s must be an array of Certificate", key);
		luaL_checkcertificate(L, -1);
		lua_pop(L, 1);
	}
	lua_pop(L, 1);
}

static VerifyPurpose CheckPurpose(lua_State* L, int tableIdx) {
	VerifyPurpose purpose = PURPOSE_SERVER;
	lua_getfield(L, tableIdx, "Purpose");
	if (!lua_isnil(L, -1)) {
		if (lua_type(L, -1) != LUA_TSTRING)
			luaL_error(L, "Certificate:Verify: Purpose must be a string");
		const char* name = lua_tostring(L, -1);
		if (strcmp(name, "server") == 0)
			purpose = PURPOSE_SERVER;
		else if (strcmp(name, "client") == 0)
			purpose = PURPOSE_CLIENT;
		else if (strcmp(name, "ca") == 0)
			purpose = PURPOSE_CA;
		else
			luaL_error(L, "Certificate:Verify: Purpose must be \"server\", \"client\" or \"ca\"");
	}
	lua_pop(L, 1);
	return purpose;
}

static void CheckVerifyOptions(lua_State* L, int tableIdx) {
	luaL_checktype(L, tableIdx, LUA_TTABLE);
	CheckCertificateList(L, tableIdx, "Trusted", true);
	CheckCertificateList(L, tableIdx, "Intermediates", false);
	CheckPurpose(L, tableIdx);

	lua_getfield(L, tableIdx, "Time");
	if (!lua_isnil(L, -1) && !lua_isdatetime(L, -1))
		luaL_error(L, "Certificate:Verify: Time must be a DateTime");
	lua_pop(L, 1);

	lua_getfield(L, tableIdx, "Host");
	if (!lua_isnil(L, -1) && (lua_type(L, -1) != LUA_TSTRING || lua_rawlen(L, -1) == 0))
		luaL_error(L, "Certificate:Verify: Host must be a non-empty string");
	lua_pop(L, 1);
}

// Only after CheckVerifyOptions, so nothing here raises. The stack takes its own reference.
static bool CollectCertificates(lua_State* L, int tableIdx, const char* key, STACK_OF(X509)* stack) {
	lua_getfield(L, tableIdx, key);
	bool ok = true;
	if (lua_istable(L, -1)) {
		lua_Integer count = (lua_Integer)lua_rawlen(L, -1);
		for (lua_Integer i = 1; ok && i <= count; i++) {
			lua_rawgeti(L, -1, i);
			X509* cert = ((LuaCertificate*)lua_touserdata(L, -1))->cert;
			ok = X509_up_ref(cert) == 1;
			if (ok && sk_X509_push(stack, cert) <= 0) {
				X509_free(cert);
				ok = false;
			}
			lua_pop(L, 1);
		}
	}
	lua_pop(L, 1);
	return ok;
}

static bool ConfigureContext(lua_State* L, int tableIdx, X509_STORE_CTX* context, VerifyPurpose purpose) {
	// Any trusted certificate acts as an anchor, so an intermediate can be trusted without its root.
	X509_STORE_CTX_set_flags(context, X509_V_FLAG_PARTIAL_CHAIN);

	int purposeId = X509_PURPOSE_ANY;
	if (purpose == PURPOSE_SERVER)
		purposeId = X509_PURPOSE_SSL_SERVER;
	else if (purpose == PURPOSE_CLIENT)
		purposeId = X509_PURPOSE_SSL_CLIENT;
	if (X509_STORE_CTX_set_purpose(context, purposeId) != 1)
		return false;

	lua_getfield(L, tableIdx, "Time");
	if (lua_isdatetime(L, -1)) {
		int64_t seconds = (lua_todatetime(L, -1)->ticks - DT_UNIX_EPOCH_TICKS) / DT_TICKS_PER_SECOND;
		X509_STORE_CTX_set_time(context, 0, (time_t)seconds);
	}
	lua_pop(L, 1);

	bool ok = true;
	lua_getfield(L, tableIdx, "Host");
	if (lua_isstring(L, -1)) {
		const char*         host      = lua_tostring(L, -1);
		X509_VERIFY_PARAM*  parameter = X509_STORE_CTX_get0_param(context);
		ASN1_OCTET_STRING*  address   = a2i_IPADDRESS(host);
		if (address) {
			ASN1_OCTET_STRING_free(address);
			ok = X509_VERIFY_PARAM_set1_ip_asc(parameter, host) == 1;
		} else {
			ok = X509_VERIFY_PARAM_set1_host(parameter, host, 0) == 1;
		}
	}
	lua_pop(L, 1);
	return ok;
}

int Certificate_Verify(lua_State* L) {
	LuaCertificate* userdata = luaL_checkcertificate(L, 1);
	CheckVerifyOptions(L, 2);
	VerifyPurpose purpose = CheckPurpose(L, 2);

	X509_STORE*     store     = X509_STORE_new();
	X509_STORE_CTX* context   = X509_STORE_CTX_new();
	STACK_OF(X509)* trusted   = sk_X509_new_null();
	STACK_OF(X509)* untrusted = sk_X509_new_null();
	bool ok = store && context && trusted && untrusted
		&& CollectCertificates(L, 2, "Trusted", trusted)
		&& CollectCertificates(L, 2, "Intermediates", untrusted);
	for (int i = 0; ok && i < sk_X509_num(trusted); i++)
		ok = X509_STORE_add_cert(store, sk_X509_value(trusted, i)) == 1;
	ok = ok && X509_STORE_CTX_init(context, store, userdata->cert, untrusted) == 1
		&& ConfigureContext(L, 2, context, purpose);

	int         verified = 0;
	const char* reason   = NULL;
	if (ok) {
		verified = X509_verify_cert(context);
		if (verified == 1 && purpose == PURPOSE_CA && X509_check_ca(userdata->cert) != 1) {
			verified = 0;
			reason   = "certificate is not a CA";
		} else if (verified != 1) {
			reason = X509_verify_cert_error_string(X509_STORE_CTX_get_error(context));
		}
	}

	X509_STORE_CTX_free(context);
	X509_STORE_free(store);
	sk_X509_pop_free(trusted, X509_free);
	sk_X509_pop_free(untrusted, X509_free);
	if (!ok)
		return CertificatePushError(L, "Certificate:Verify: could not set up the verification");

	ERR_clear_error();
	lua_pushboolean(L, verified == 1);
	if (verified == 1)
		return 1;
	lua_pushstring(L, reason);
	return 2;
}
