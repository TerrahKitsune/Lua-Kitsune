#include "certificate/LuaCertificate.h"
#include <openssl/bio.h>
#include <openssl/err.h>
#include <string.h>

// Userdata

LuaPrivateKey* lua_pushprivatekey(lua_State* L, EVP_PKEY* key) {
	LuaPrivateKey* userdata = (LuaPrivateKey*)lua_newuserdata(L, sizeof(LuaPrivateKey));
	userdata->key = key;
	luaL_getmetatable(L, LUAPRIVATEKEY);
	lua_setmetatable(L, -2);
	return userdata;
}

LuaPrivateKey* luaL_checkprivatekey(lua_State* L, int idx) {
	LuaPrivateKey* userdata = (LuaPrivateKey*)luaL_checkudata(L, idx, LUAPRIVATEKEY);
	if (!userdata->key)
		luaL_error(L, "PrivateKey is not valid");
	return userdata;
}

int lua_isprivatekey(lua_State* L, int idx) {
	return luaL_testudata(L, idx, LUAPRIVATEKEY) != NULL;
}

LuaCertificate* lua_pushcertificate(lua_State* L, X509* cert) {
	LuaCertificate* userdata = (LuaCertificate*)lua_newuserdata(L, sizeof(LuaCertificate));
	userdata->cert = cert;
	luaL_getmetatable(L, LUACERTIFICATE);
	lua_setmetatable(L, -2);
	return userdata;
}

LuaCertificate* luaL_checkcertificate(lua_State* L, int idx) {
	LuaCertificate* userdata = (LuaCertificate*)luaL_checkudata(L, idx, LUACERTIFICATE);
	if (!userdata->cert)
		luaL_error(L, "Certificate is not valid");
	return userdata;
}

int lua_iscertificate(lua_State* L, int idx) {
	return luaL_testudata(L, idx, LUACERTIFICATE) != NULL;
}

int PrivateKey_GC(lua_State* L) {
	LuaPrivateKey* userdata = (LuaPrivateKey*)luaL_testudata(L, 1, LUAPRIVATEKEY);
	if (userdata && userdata->key) {
		EVP_PKEY_free(userdata->key);
		userdata->key = NULL;
	}
	return 0;
}

int PrivateKey_ToString(lua_State* L) {
	LuaPrivateKey* userdata = (LuaPrivateKey*)luaL_testudata(L, 1, LUAPRIVATEKEY);
	if (userdata && userdata->key)
		lua_pushfstring(L, "PrivateKey (%p)", (void*)userdata);
	else
		lua_pushliteral(L, "PrivateKey (disposed)");
	return 1;
}

int Certificate_GC(lua_State* L) {
	LuaCertificate* userdata = (LuaCertificate*)luaL_testudata(L, 1, LUACERTIFICATE);
	if (userdata && userdata->cert) {
		X509_free(userdata->cert);
		userdata->cert = NULL;
	}
	return 0;
}

int Certificate_ToString(lua_State* L) {
	LuaCertificate* userdata = (LuaCertificate*)luaL_testudata(L, 1, LUACERTIFICATE);
	if (userdata && userdata->cert)
		lua_pushfstring(L, "Certificate (%p)", (void*)userdata);
	else
		lua_pushliteral(L, "Certificate (disposed)");
	return 1;
}

// Shared helpers

int CertificatePushError(lua_State* L, const char* what) {
	char detail[256] = "";
	unsigned long code = ERR_peek_last_error();
	if (code)
		ERR_error_string_n(code, detail, sizeof(detail));
	ERR_clear_error();

	lua_pushnil(L);
	if (detail[0] != '\0')
		lua_pushfstring(L, "%s: %s", what, detail);
	else
		lua_pushstring(L, what);
	return 2;
}

void CertificatePushBio(lua_State* L, BIO* bio) {
	char* data = NULL;
	long  length = BIO_get_mem_data(bio, &data);
	lua_pushlstring(L, data, (size_t)length);
	BIO_free(bio);
}

const char* CertificateOptionalPassword(lua_State* L, int idx, size_t* length) {
	if (lua_isnoneornil(L, idx))
		return NULL;
	if (lua_type(L, idx) != LUA_TSTRING)
		luaL_typeerror(L, idx, "string");
	const char* password = lua_tolstring(L, idx, length);
	if (*length == 0)
		luaL_argerror(L, idx, "password must not be empty");
	return password;
}

const char* CertificateOptionString(lua_State* L, int tableIdx, const char* function, const char* key, const char* fallback) {
	lua_getfield(L, tableIdx, key);
	const char* value = fallback;
	if (!lua_isnil(L, -1)) {
		if (lua_type(L, -1) != LUA_TSTRING)
			luaL_error(L, "Certificate.%s: %s must be a string", function, key);
		value = lua_tostring(L, -1);
	}
	lua_pop(L, 1);
	return value;
}

lua_Integer CertificateOptionInteger(lua_State* L, int tableIdx, const char* function, const char* key, lua_Integer fallback) {
	lua_getfield(L, tableIdx, key);
	lua_Integer value = fallback;
	if (!lua_isnil(L, -1)) {
		int isInteger = 0;
		value = lua_tointegerx(L, -1, &isInteger);
		if (!isInteger)
			luaL_error(L, "Certificate.%s: %s must be an integer", function, key);
	}
	lua_pop(L, 1);
	return value;
}

const char* CertificateKeyTypeName(const EVP_PKEY* key) {
	switch (EVP_PKEY_get_base_id(key)) {
	case EVP_PKEY_RSA:
		return "rsa";
	case EVP_PKEY_EC:
		return "ec";
	case EVP_PKEY_ED25519:
		return "ed25519";
	default:
		return NULL;
	}
}
