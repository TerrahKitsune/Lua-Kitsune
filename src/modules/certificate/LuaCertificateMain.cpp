#include "certificate/LuaCertificate.h"
#include "certificate/LuaCertificateMain.h"

static const luaL_Reg certificateFunctions[] = {
	{ "GenerateKey",   Certificate_GenerateKey   },
	{ "LoadKey",       Certificate_LoadKey       },
	{ "Load",          Certificate_Load          },
	{ "SelfSign",      Certificate_SelfSign      },
	{ "CreateRequest", Certificate_CreateRequest },
	{ "Sign",          Certificate_Sign          },
	{ NULL, NULL }
};

static const luaL_Reg privateKeyMeta[] = {
	{ "__gc",       PrivateKey_GC       },
	{ "__tostring", PrivateKey_ToString },
	{ NULL, NULL }
};

static const luaL_Reg privateKeyMethods[] = {
	{ "GetType",        PrivateKey_GetType        },
	{ "GetBits",        PrivateKey_GetBits        },
	{ "ToPem",          PrivateKey_ToPem          },
	{ "GetPublicPem",   PrivateKey_GetPublicPem   },
	{ "ToOpenSsh",      PrivateKey_ToOpenSsh      },
	{ "GetPublicSsh",   PrivateKey_GetPublicSsh   },
	{ "GetFingerprint", PrivateKey_GetFingerprint },
	{ NULL, NULL }
};

static const luaL_Reg certificateMeta[] = {
	{ "__gc",       Certificate_GC       },
	{ "__tostring", Certificate_ToString },
	{ NULL, NULL }
};

static const luaL_Reg certificateMethods[] = {
	{ "ToPem",          Certificate_ToPem          },
	{ "GetSubject",     Certificate_GetSubject     },
	{ "GetIssuer",      Certificate_GetIssuer      },
	{ "GetNotBefore",   Certificate_GetNotBefore   },
	{ "GetNotAfter",    Certificate_GetNotAfter    },
	{ "GetSerial",      Certificate_GetSerial      },
	{ "GetDnsNames",    Certificate_GetDnsNames    },
	{ "GetIpAddresses", Certificate_GetIpAddresses },
	{ "GetFingerprint", Certificate_GetFingerprint },
	{ "IsExpired",      Certificate_IsExpired      },
	{ "MatchesKey",     Certificate_MatchesKey     },
	{ "MatchesHost",    Certificate_MatchesHost    },
	{ "Verify",         Certificate_Verify         },
	{ NULL, NULL }
};

static void CertificateRegisterType(lua_State* L, const char* name, const luaL_Reg* meta, const luaL_Reg* methods) {
	luaL_newmetatable(L, name);
	luaL_setfuncs(L, meta, 0);
	lua_pushliteral(L, "__index");
	lua_newtable(L);
	luaL_setfuncs(L, methods, 0);
	lua_rawset(L, -3);
	lua_pop(L, 1);
}

int luaopen_certificate(lua_State* L) {
	luaL_newlibtable(L, certificateFunctions);
	luaL_setfuncs(L, certificateFunctions, 0);

	CertificateRegisterType(L, LUAPRIVATEKEY,  privateKeyMeta,  privateKeyMethods);
	CertificateRegisterType(L, LUACERTIFICATE, certificateMeta, certificateMethods);

	return 1;
}
