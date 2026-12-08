#pragma once
#include "LuaMainInclude.h"
#include <openssl/evp.h>
#include <openssl/x509.h>

#define LUAPRIVATEKEY  "LUAPRIVATEKEY"
#define LUACERTIFICATE "LUACERTIFICATE"

typedef struct LuaPrivateKey {
	EVP_PKEY* key;
} LuaPrivateKey;

typedef struct LuaCertificate {
	X509* cert;
} LuaCertificate;

// The push helpers take ownership of the OpenSSL object.
LuaPrivateKey*  lua_pushprivatekey(lua_State* L, EVP_PKEY* key);
LuaPrivateKey*  luaL_checkprivatekey(lua_State* L, int idx);
int             lua_isprivatekey(lua_State* L, int idx);
LuaCertificate* lua_pushcertificate(lua_State* L, X509* cert);
LuaCertificate* luaL_checkcertificate(lua_State* L, int idx);
int             lua_iscertificate(lua_State* L, int idx);

// Pushes nil and "<what>: <last OpenSSL error>", clears the OpenSSL error queue, returns 2.
int CertificatePushError(lua_State* L, const char* what);

// Pushes the content of `bio` as a Lua string and frees the bio.
void CertificatePushBio(lua_State* L, BIO* bio);

// The optional password argument at idx: NULL when absent, raises when not a non-empty string.
const char* CertificateOptionalPassword(lua_State* L, int idx, size_t* length);

// Module functions
int Certificate_GenerateKey(lua_State* L);
int Certificate_LoadKey(lua_State* L);
int Certificate_Load(lua_State* L);
int Certificate_SelfSign(lua_State* L);
int Certificate_CreateRequest(lua_State* L);
int Certificate_Sign(lua_State* L);

// PrivateKey methods
int PrivateKey_GC(lua_State* L);
int PrivateKey_ToString(lua_State* L);
int PrivateKey_GetType(lua_State* L);
int PrivateKey_GetBits(lua_State* L);
int PrivateKey_ToPem(lua_State* L);
int PrivateKey_GetPublicPem(lua_State* L);
int PrivateKey_ToOpenSsh(lua_State* L);
int PrivateKey_GetPublicSsh(lua_State* L);
int PrivateKey_GetFingerprint(lua_State* L);

// Certificate methods
int Certificate_GC(lua_State* L);
int Certificate_ToString(lua_State* L);
int Certificate_ToPem(lua_State* L);
int Certificate_GetSubject(lua_State* L);
int Certificate_GetIssuer(lua_State* L);
int Certificate_GetNotBefore(lua_State* L);
int Certificate_GetNotAfter(lua_State* L);
int Certificate_GetSerial(lua_State* L);
int Certificate_GetDnsNames(lua_State* L);
int Certificate_GetIpAddresses(lua_State* L);
int Certificate_GetFingerprint(lua_State* L);
int Certificate_IsExpired(lua_State* L);
int Certificate_MatchesKey(lua_State* L);
int Certificate_MatchesHost(lua_State* L);
int Certificate_Verify(lua_State* L);

// Options tables: the table is at tableIdx, and a returned string stays valid while it is there.
const char* CertificateOptionString(lua_State* L, int tableIdx, const char* function, const char* key, const char* fallback);
lua_Integer CertificateOptionInteger(lua_State* L, int tableIdx, const char* function, const char* key, lua_Integer fallback);

// "rsa", "ec" or "ed25519"; NULL for any other kind of key.
const char* CertificateKeyTypeName(const EVP_PKEY* key);
