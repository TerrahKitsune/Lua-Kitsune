#pragma once
#include "mcp/LuaMCP.h"

// mcp:Start() for an HTTP instance (the server userdata is at index 1) -> ok [, errmsg]
int McpHttpStart(lua_State* L, LuaMcpServer* server);
