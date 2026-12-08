cmake_minimum_required(VERSION 3.20)
project(LuaKitsune CXX C)

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_C_STANDARD 99)

# ── Compiler flags ────────────────────────────────────────────────────────────
if(CMAKE_CXX_COMPILER_ID MATCHES "GNU|Clang")
	add_compile_options(-Wall -Wno-unused-function -Wno-unused-variable)
endif()

# AddressSanitizer + LeakSanitizer build, used by build-linux-asan-and-test.ps1.
# The host process (dotnet) is not instrumented, so the runtime must be LD_PRELOADed.
option(KITSUNE_SANITIZE "Build with AddressSanitizer and LeakSanitizer" OFF)
if(KITSUNE_SANITIZE)
	add_compile_options(-fsanitize=address -fno-omit-frame-pointer)
	add_link_options(-fsanitize=address)
endif()

# ── Lua core static library ───────────────────────────────────────────────────
# Compile all Lua C files into a static lib that is linked into KitsuneEngine.
# lua.c (standalone interpreter) and luac.c (compiler) are not present in this
# repo so no exclusion is needed.
file(GLOB LUA_SOURCES "${CMAKE_SOURCE_DIR}/Lua/*.c")
add_library(lua_core STATIC ${LUA_SOURCES})
target_include_directories(lua_core PUBLIC "${CMAKE_SOURCE_DIR}/Lua")

# Lua objects are linked into KitsuneEngine.so — must be position-independent.
set_target_properties(lua_core PROPERTIES POSITION_INDEPENDENT_CODE ON)

# ── KitsuneEngine shared library ─────────────────────────────────────────────
# Barebones build: external-dependency modules (MySQL, PostgreSQL, Redis, ImGui,
# etc.) are compiled out via KITSUNE_BAREBONES.  Only in-memory modules and the
# core scheduler are compiled.
set(KITSUNE_ENGINE_SOURCES
	# ── Lua debug/hook bridge ─────────────────────────────────────────────────
	src/engine/KitsuneLuaDebug.cpp

	# ── Core scheduler ─────────────────────────────────────────────────────
	src/engine/KitsuneEngine.cpp
	src/engine/KitsuneUserdata.cpp
	src/modules/tasks/LuaTasks.cpp
	src/modules/tasks/LuaTasksMain.cpp
	src/engine/Mem.cpp
	src/engine/LuaEngineBuiltins.cpp
	src/engine/LuaMisc.cpp
	src/engine/KitsuneFile.cpp       # UTF-8 C-runtime wrappers (wide CRT on Windows)
	src/engine/KitsuneStdlib.cpp     # UTF-8 file names for Lua's io / os / loadfile / require

	# ── MCP (Model Context Protocol server) ─────────────────────────────────
	src/modules/mcp/LuaMCP.cpp
	src/modules/mcp/LuaMCPHttp.cpp
	src/modules/mcp/LuaMCPMain.cpp

	# ── Hashing / encoding ─────────────────────────────────────────────────
	src/modules/base64/LuaBase64.cpp
	src/modules/base64/LuaBase64Main.cpp
	src/modules/md5/LuaMD5.cpp
	src/modules/md5/LuaMD5Main.cpp
	md5.c
	src/modules/sha1/LuaSHA1.cpp
	src/modules/sha1/LuaSHA1Main.cpp
	sha1.c
	src/modules/sha256/LuaSHA256.cpp
	src/modules/sha256/LuaSHA256Main.cpp
	sha256.c
	src/engine/Bencode.cpp
	src/engine/MemoryManager.cpp

	# ── JSON ───────────────────────────────────────────────────────────────
	src/modules/json/LuaJson.cpp
	src/modules/json/LuaJsonMain.cpp

	# ── MsgPack ─────────────────────────────────────────────────────────────
	src/modules/msgpack/LuaMsgPack.cpp
	src/modules/msgpack/LuaMsgPackMain.cpp
	msgpack/src/objectc.c
	msgpack/src/unpack.c
	msgpack/src/version.c
	msgpack/src/vrefbuffer.c
	msgpack/src/zone.c

	# ── Text (UTF-8 / UTF-16 / code page helpers) ───────────────────────────
	src/modules/text/LuaText.cpp
	src/modules/text/LuaTextMain.cpp

	# ── UInt (unsigned 64-bit integer type) ──────────────────────────────────
	src/modules/uint/LuaUInt.cpp
	src/modules/uint/LuaUIntMain.cpp

	# ── Identifier (UUID/OID type) ───────────────────────────────────────────
	src/modules/identifier/LuaIdentifier.cpp
	src/modules/identifier/LuaIdentifierMain.cpp

	# ── DateTime (UTC/offset date-time type) ─────────────────────────────────
	src/modules/datetime/LuaDateTime.cpp
	src/modules/datetime/LuaDateTimeMain.cpp

	# ── Decimal (128-bit fixed-point decimal type) ───────────────────────────
	src/modules/decimal/LuaDecimal.cpp
	src/modules/decimal/LuaDecimalMain.cpp

	# ── TimeSpan (signed duration type) ──────────────────────────────────────
	src/modules/timespan/LuaTimeSpan.cpp
	src/modules/timespan/LuaTimeSpanMain.cpp

	# ── CSV ────────────────────────────────────────────────────────────────
	src/modules/csv/LuaCSV.cpp
	src/modules/csv/LuaCSVMain.cpp

	# ── XML (pugixml, bundled) ───────────────────────────────────────────────
	src/modules/xml/LuaXml.cpp
	src/modules/xml/LuaXmlMain.cpp
	pugixml/pugixml.cpp

	# ── YAML (libyaml, bundled) ──────────────────────────────────────────────
	src/modules/yaml/LuaYaml.cpp
	src/modules/yaml/LuaYamlMain.cpp
	libyaml/src/api.c
	libyaml/src/dumper.c
	libyaml/src/emitter.c
	libyaml/src/loader.c
	libyaml/src/parser.c
	libyaml/src/reader.c
	libyaml/src/scanner.c
	libyaml/src/writer.c

	# ── TOML (tomlc99, bundled) ───────────────────────────────────────────────
	src/modules/toml/LuaToml.cpp
	src/modules/toml/LuaTomlMain.cpp
	tomlc99/toml.c

	# ── INI (pure C, no library) ─────────────────────────────────────────────
	src/modules/ini/LuaIni.cpp
	src/modules/ini/LuaIniMain.cpp
	src/modules/alivetoken/LuaAliveToken.cpp
	src/modules/alivetoken/LuaAliveTokenMain.cpp

	# ── Stream infrastructure (used by the variable bridge) ─────────────────
	src/modules/stream/LuaStream.cpp
	src/modules/stream/LuaStreamMemory.cpp
	src/modules/stream/LuaStreamFile.cpp
	src/modules/stream/LuaStreamMain.cpp

	# ── Compression (miniz, bundled — same library on all platforms) ──────────────────
	miniz.c

	# ── AES encryption ────────────────────────────────────────────────────────────────
	src/modules/aes/LuaAes.cpp
	src/modules/aes/LuaAesMain.cpp
	aes.c

	# ── Timer (std::chrono::steady_clock — same on all platforms) ──────────────────────
	src/modules/timer/LuaTimer.cpp
	src/modules/timer/LuaTimerMain.cpp

	# ── FileSystem ─────────────────────────────────────────────────────────────────────
	src/modules/filesystem/LuaFileSystem.cpp
	src/modules/filesystem/LuaFileSystemMain.cpp

	# ── Image (stb_image decode + stb_image_write encode, both header-only and bundled
	#           in stb/; SVG via nanosvg, header-only and bundled in nanosvg/; PNG
	#           tEXt/iTXt tag support is hand-rolled on top, using miniz's
	#           mz_crc32 -- see LuaImage.cpp) ─────────────────────────────────────────
	src/modules/image/LuaImage.cpp
	src/modules/image/LuaImageMain.cpp

	# ── Sound (dr_wav.h decode/encode, header-only and bundled in dr_libs/;
	#          float32 PCM editing -- see LuaSound.cpp) ────────────────────────────────
	src/modules/sound/LuaSound.cpp
	src/modules/sound/LuaSoundMain.cpp

	# ── OGG/Vorbis (libogg + libvorbis, bundled source -- see LuaSoundVorbis.cpp) ──────
	libogg/src/bitwise.c
	libogg/src/framing.c
	libvorbis/lib/mdct.c
	libvorbis/lib/smallft.c
	libvorbis/lib/block.c
	libvorbis/lib/envelope.c
	libvorbis/lib/window.c
	libvorbis/lib/lsp.c
	libvorbis/lib/lpc.c
	libvorbis/lib/analysis.c
	libvorbis/lib/synthesis.c
	libvorbis/lib/psy.c
	libvorbis/lib/info.c
	libvorbis/lib/floor1.c
	libvorbis/lib/floor0.c
	libvorbis/lib/res0.c
	libvorbis/lib/mapping0.c
	libvorbis/lib/registry.c
	libvorbis/lib/codebook.c
	libvorbis/lib/sharedbook.c
	libvorbis/lib/lookup.c
	libvorbis/lib/bitrate.c
	libvorbis/lib/vorbisfile.c
	libvorbis/lib/vorbisenc.c
	src/modules/sound/LuaSoundVorbis.cpp

	# ── Mutex (POSIX named semaphores on Linux) ────────────────────────────────────────
	src/modules/mutex/LuaMutex.cpp
	src/modules/mutex/LuaMutexMain.cpp

	# ── SQLite (bundled amalgamation) ─────────────────────────────────────────────────
	src/modules/sqlite/LuaSQLite.cpp
	src/modules/sqlite/LuaSQLiteMain.cpp
	SQLite/sqlite3.c

	# ── DuckDB (bundled amalgamation) ──────────────────────────────────────────────────
	src/modules/duckdb/LuaDuckDB.cpp
	src/modules/duckdb/LuaDuckDBMain.cpp
	DuckDB/duckdb.cpp

	# ── Process management (cross-platform: POSIX fork/exec on Linux) ─────────────────
	src/modules/process/LuaProcess.cpp
	src/modules/process/LuaProcessMain.cpp

	# ── Hardware sensors (CPU temp, fan, memory — WMI on Windows, hwmon on Linux) ─────
	src/modules/hardware/LuaHardware.cpp
	src/modules/hardware/LuaHardwareMain.cpp
	src/modules/hardware/LuaHardwareNvidia.cpp
)

# On Linux, hide all bundled SQLite symbols from the global dynamic-symbol table so
# they cannot clash with any system libsqlite3 that dotnet or a test dependency loads.
# PLT resolution to the wrong SQLite copy would cause allocator mismatches and
# "free(): invalid pointer" crashes.  SQLITE_API is checked in sqlite3.h and is
# only set there if it is not already defined, so defining it here wins cleanly.
if(NOT WIN32)
	set(_sqlite_hidden "SQLITE_API=__attribute__((visibility(\"hidden\")))")
	set_source_files_properties(
		SQLite/sqlite3.c src/modules/sqlite/LuaSQLite.cpp src/modules/sqlite/LuaSQLiteMain.cpp
		PROPERTIES COMPILE_DEFINITIONS "${_sqlite_hidden};SQLITE_ENABLE_MATH_FUNCTIONS;SQLITE_ENABLE_FTS5")
else()
	set_source_files_properties(
		SQLite/sqlite3.c
		PROPERTIES COMPILE_DEFINITIONS "SQLITE_ENABLE_MATH_FUNCTIONS;SQLITE_ENABLE_FTS5")
endif()

add_library(KitsuneEngine SHARED ${KITSUNE_ENGINE_SOURCES})

# DuckDB (bundled amalgamation, DuckDB/duckdb.cpp): matches the Windows vcxproj's
# DUCKDB_STATIC_BUILD define and DuckDB/ include dir. The vcxproj also force-includes
# duckdb_win32_preamble.h for MSVC compatibility shims that GCC/Clang don't need.
target_include_directories(KitsuneEngine PRIVATE "${CMAKE_SOURCE_DIR}/DuckDB")
target_compile_definitions(KitsuneEngine PRIVATE DUCKDB_STATIC_BUILD)

# libogg/libvorbis (bundled source, see LuaSoundVorbis.cpp) -- public headers
# live under each library's own include/ dir; internal headers sit next to
# their .c files in libvorbis/lib and resolve via quoted includes.
target_include_directories(KitsuneEngine PRIVATE
	"${CMAKE_SOURCE_DIR}/libogg/include"
	"${CMAKE_SOURCE_DIR}/libvorbis/include")

# The mode headers (libvorbis/lib/modes/setup_*.h) include each other as "modes/xxx.h",
# relative to lib/. MSVC finds them through the including .c file's directory; GCC and
# Clang only search the header's own directory, so lib/ must be on the include path
# (upstream builds with -I lib). Scoped to the vorbis sources so vorbis's generic header
# names (os.h, window.h, registry.h, ...) can't shadow anything else in the engine.
file(GLOB KITSUNE_VORBIS_SOURCES "${CMAKE_SOURCE_DIR}/libvorbis/lib/*.c")
set_source_files_properties(${KITSUNE_VORBIS_SOURCES} PROPERTIES
	INCLUDE_DIRECTORIES "${CMAKE_SOURCE_DIR}/libvorbis/lib")

# ── KITSUNE_ALL umbrella option ───────────────────────────────────────────────
# Mirrors the Windows KITSUNE_ALL preprocessor flag: enables every optional
# module in a single switch and passes -DKITSUNE_ALL to the compiler so that
# src/engine/Platform.h's cascade activates identically to the Windows vcxproj build.
option(KITSUNE_ALL "Enable all optional modules (MySQL, PostgreSQL, …)" OFF)

if(KITSUNE_ALL)
	set(KITSUNE_MYSQL    ON CACHE BOOL "Enabled by KITSUNE_ALL" FORCE)
	set(KITSUNE_POSTGRES ON CACHE BOOL "Enabled by KITSUNE_ALL" FORCE)
	set(KITSUNE_KAFKA    ON CACHE BOOL "Enabled by KITSUNE_ALL" FORCE)
	set(KITSUNE_ARCHIVE  ON CACHE BOOL "Enabled by KITSUNE_ALL" FORCE)
	set(KITSUNE_REDIS    ON CACHE BOOL "Enabled by KITSUNE_ALL" FORCE)
	set(KITSUNE_HTTP     ON CACHE BOOL "Enabled by KITSUNE_ALL" FORCE)
	set(KITSUNE_MONGO    ON CACHE BOOL "Enabled by KITSUNE_ALL" FORCE)
	set(KITSUNE_WEBP     ON CACHE BOOL "Enabled by KITSUNE_ALL" FORCE)
	set(KITSUNE_AVIF     ON CACHE BOOL "Enabled by KITSUNE_ALL" FORCE)
	set(KITSUNE_CERTIFICATE ON CACHE BOOL "Enabled by KITSUNE_ALL" FORCE)
	target_compile_definitions(KitsuneEngine PRIVATE KITSUNE_ALL)
endif()

# ── Optional Certificate support (OpenSSL) ────────────────────────────────────
option(KITSUNE_CERTIFICATE "Build the Certificate module (keys and X.509 certificates, requires OpenSSL 3)" OFF)

if(KITSUNE_CERTIFICATE)
	find_package(OpenSSL REQUIRED)

	target_sources(KitsuneEngine PRIVATE
		src/modules/certificate/LuaCertificate.cpp
		src/modules/certificate/LuaCertificateBcrypt.cpp
		src/modules/certificate/LuaCertificateBuild.cpp
		src/modules/certificate/LuaCertificateKey.cpp
		src/modules/certificate/LuaCertificateSsh.cpp
		src/modules/certificate/LuaCertificateVerify.cpp
		src/modules/certificate/LuaCertificateX509.cpp
		src/modules/certificate/LuaCertificateMain.cpp
	)

	target_compile_definitions(KitsuneEngine PRIVATE KITSUNE_CERTIFICATE)
	target_link_libraries(KitsuneEngine PRIVATE OpenSSL::SSL OpenSSL::Crypto)
endif()

# ── Optional MySQL support ────────────────────────────────────────────────────
option(KITSUNE_MYSQL "Build with MySQL support (requires libmysqlclient >= 8.0)" OFF)

if(KITSUNE_MYSQL)
	find_package(PkgConfig REQUIRED)
	pkg_check_modules(MYSQLCLIENT REQUIRED mysqlclient>=8.0)

	target_sources(KitsuneEngine PRIVATE src/modules/mysql/LuaMySQL.cpp src/modules/mysql/LuaMySQLMain.cpp)

	target_compile_definitions(KitsuneEngine PRIVATE KITSUNE_MYSQL)
	target_include_directories(KitsuneEngine PRIVATE ${MYSQLCLIENT_INCLUDE_DIRS})
	target_link_libraries(KitsuneEngine PRIVATE ${MYSQLCLIENT_LINK_LIBRARIES})
endif()

# ── Optional HTTP + WebSocket support (libcurl + libevent 2.2) ────────────────
option(KITSUNE_HTTP "Build with HTTP/WebSocket support (requires libcurl >= 7.86.0 with --enable-websockets)" OFF)

if(KITSUNE_HTTP)
	find_package(CURL 7.86.0 REQUIRED)

	# ── libevent ──────────────────────────────────────────────────────────────
	# Always use the bundled libevent so WebSocket (event2/ws.h, libevent 2.2)
	# is available on every platform.
	# Windows: pre-built .lib files in libevent/lib (or libevent/debug/lib).
	# Linux:   static .a files built by build-linux-and-test.ps1 and placed in
	#          libevent/linux/lib.  The build script clones libevent 2.2 from
	#          GitHub and builds it with OpenSSL support (HTTPS for HttpServer).
	set(LIBEVENT_BUNDLED_INCLUDE "${CMAKE_SOURCE_DIR}/libevent/include")

	if(WIN32)
		if(CMAKE_BUILD_TYPE STREQUAL "Debug")
			set(LIBEVENT_BUNDLED_LIBDIR "${CMAKE_SOURCE_DIR}/libevent/debug/lib")
			set(LIBEVENT_LIBS eventd event_cored event_extrad event_openssld)
		else()
			set(LIBEVENT_BUNDLED_LIBDIR "${CMAKE_SOURCE_DIR}/libevent/lib")
			set(LIBEVENT_LIBS event event_core event_extra event_openssl)
		endif()
		link_directories(${LIBEVENT_BUNDLED_LIBDIR})
		set(LIBEVENT_LINK_LIBRARIES ${LIBEVENT_LIBS})
	else()
		set(LIBEVENT_BUNDLED_LIBDIR "${CMAKE_SOURCE_DIR}/libevent/linux/lib")
		if(NOT EXISTS "${LIBEVENT_BUNDLED_LIBDIR}/libevent.a" OR NOT EXISTS "${LIBEVENT_BUNDLED_LIBDIR}/libevent_openssl.a")
			message(FATAL_ERROR
				"Bundled libevent 2.2 static libs (with OpenSSL support) not found at ${LIBEVENT_BUNDLED_LIBDIR}.\n"
				"Run build-linux-and-test.ps1 once to build them, or run:\n"
				"  bash build-libevent-linux.sh\n"
				"from the repo root inside WSL.")
		endif()
		# The Linux-specific event-config.h (generated by cmake during the libevent
		# build) must come before the bundled Windows headers so that platform types
		# like ev_ssize_t resolve correctly on Linux.
		set(LIBEVENT_BUNDLED_INCLUDE
			"${CMAKE_SOURCE_DIR}/libevent/linux/include"
			"${CMAKE_SOURCE_DIR}/libevent/include")
		set(LIBEVENT_LINK_LIBRARIES
			"${LIBEVENT_BUNDLED_LIBDIR}/libevent.a"
			"${LIBEVENT_BUNDLED_LIBDIR}/libevent_core.a"
			"${LIBEVENT_BUNDLED_LIBDIR}/libevent_extra.a"
			"${LIBEVENT_BUNDLED_LIBDIR}/libevent_openssl.a")
	endif()

	find_package(OpenSSL REQUIRED)

		target_sources(KitsuneEngine PRIVATE
		src/modules/httpclient/LuaHttpClient.cpp src/modules/httpclient/LuaHttpClientMain.cpp
		src/modules/httpserver/LuaHttpServerRequest.cpp src/modules/httpserver/LuaHttpServerResponse.cpp
		src/modules/httpserver/LuaHttpServer.cpp src/modules/httpserver/LuaHttpServerMain.cpp
		src/modules/websocket/LuaWebSocket.cpp src/modules/websocket/LuaWebSocketMain.cpp
		src/modules/tcp/LuaTCPListener.cpp src/modules/tcp/LuaTCPMain.cpp)

	target_compile_definitions(KitsuneEngine PRIVATE KITSUNE_HTTP KITSUNE_WEBSOCKET)
	# Suppress _strdup deprecation on Linux — consistent with Windows build flags
	target_compile_definitions(KitsuneEngine PRIVATE _CRT_SECURE_NO_WARNINGS)

	target_include_directories(KitsuneEngine PRIVATE ${LIBEVENT_BUNDLED_INCLUDE})
	target_link_libraries(KitsuneEngine PRIVATE CURL::libcurl ${LIBEVENT_LINK_LIBRARIES} OpenSSL::SSL OpenSSL::Crypto)

	message(STATUS "WebSocket support: enabled (bundled libevent 2.2)")
endif()

# ── Optional PostgreSQL support ───────────────────────────────────────────────
option(KITSUNE_POSTGRES "Build with PostgreSQL support (requires libpq)" OFF)

if(KITSUNE_POSTGRES)
	find_package(PkgConfig REQUIRED)
	pkg_check_modules(LIBPQ REQUIRED libpq)

	target_sources(KitsuneEngine PRIVATE src/modules/postgres/LuaPostgres.cpp src/modules/postgres/LuaPostgresMain.cpp)

	target_compile_definitions(KitsuneEngine PRIVATE KITSUNE_POSTGRES)
	target_include_directories(KitsuneEngine PRIVATE ${LIBPQ_INCLUDE_DIRS})
	target_link_libraries(KitsuneEngine PRIVATE ${LIBPQ_LINK_LIBRARIES})
endif()

# ── Optional Kafka support ────────────────────────────────────────────────────
option(KITSUNE_KAFKA "Build with Kafka support (requires librdkafka >= 1.9)" OFF)

if(KITSUNE_KAFKA)
	find_package(PkgConfig REQUIRED)
	pkg_check_modules(RDKAFKA REQUIRED rdkafka>=1.9)

	target_sources(KitsuneEngine PRIVATE
		src/modules/kafka/LuaKafka.cpp
		src/modules/kafka/LuaKafkaConsumer.cpp
		src/modules/kafka/LuaKafkaProducer.cpp
		src/modules/kafka/LuaKafkaHelpers.cpp
		src/modules/kafka/LuaKafkaMain.cpp
	)

	target_compile_definitions(KitsuneEngine PRIVATE KITSUNE_KAFKA)
	target_include_directories(KitsuneEngine PRIVATE ${RDKAFKA_INCLUDE_DIRS})
	target_link_libraries(KitsuneEngine PRIVATE ${RDKAFKA_LINK_LIBRARIES})
endif()

# ── Optional Archive support ──────────────────────────────────────────────────
option(KITSUNE_ARCHIVE "Build with Archive support (requires libarchive >= 3.2)" OFF)

if(KITSUNE_ARCHIVE)
	find_package(LibArchive 3.2 REQUIRED)

	target_sources(KitsuneEngine PRIVATE src/modules/archive/LuaArchive.cpp src/modules/archive/LuaArchiveMain.cpp)

	target_compile_definitions(KitsuneEngine PRIVATE KITSUNE_ARCHIVE)
	target_include_directories(KitsuneEngine PRIVATE ${LibArchive_INCLUDE_DIRS})
	target_link_libraries(KitsuneEngine PRIVATE ${LibArchive_LIBRARIES})
endif()

# ── Optional Redis support ─────────────────────────────────────────────
option(KITSUNE_REDIS "Build with Redis support (requires hiredis >= 1.0 with SSL)" OFF)

if(KITSUNE_REDIS)
	find_package(PkgConfig REQUIRED)
	pkg_check_modules(HIREDIS REQUIRED hiredis)
	find_package(OpenSSL REQUIRED)

	target_sources(KitsuneEngine PRIVATE
		src/modules/redis/LuaRedis.cpp
		src/modules/redis/LuaRedisMain.cpp
		src/modules/redis/LuaRedisPubSub.cpp
		src/modules/redis/LuaRedisKey.cpp
		src/modules/redis/LuaRedisString.cpp
		src/modules/redis/LuaRedisValue.cpp
		src/modules/redis/LuaRedisStream.cpp
		src/modules/redis/LuaRedisJson.cpp
	)

	target_compile_definitions(KitsuneEngine PRIVATE KITSUNE_REDIS)
	target_link_libraries(KitsuneEngine PRIVATE
		${HIREDIS_LIBRARIES}
		hiredis_ssl
		OpenSSL::SSL
		OpenSSL::Crypto
	)
endif()

option(KITSUNE_MONGO "Build with MongoDB support (requires libmongoc 2.x, or 1.x >= 1.17)" OFF)

if(KITSUNE_MONGO)
	find_package(PkgConfig REQUIRED)
	# libmongoc 2.x (what the Windows build links) renamed its pkg-config module from
	# libmongoc-1.0 to mongoc2; take whichever is installed, preferring 2.x.
	pkg_search_module(MONGOC REQUIRED mongoc2 libmongoc-1.0)

	target_sources(KitsuneEngine PRIVATE
		src/modules/mongodb/LuaMongoDB.cpp
		src/modules/mongodb/LuaMongoDBMain.cpp
	)

	target_compile_definitions(KitsuneEngine PRIVATE KITSUNE_MONGO)
	target_include_directories(KitsuneEngine PRIVATE ${MONGOC_INCLUDE_DIRS})
	target_link_libraries(KitsuneEngine PRIVATE ${MONGOC_LIBRARIES})
endif()

# ── Optional WebP decoding in Image ───────────────────────────────────────────
option(KITSUNE_WEBP "Build Image with WebP decoding (requires libwebp and libwebpdemux)" OFF)

if(KITSUNE_WEBP)
	find_package(PkgConfig REQUIRED)
	pkg_check_modules(WEBP REQUIRED libwebp libwebpdemux)

	target_compile_definitions(KitsuneEngine PRIVATE KITSUNE_WEBP)
	target_include_directories(KitsuneEngine PRIVATE ${WEBP_INCLUDE_DIRS})
	target_link_libraries(KitsuneEngine PRIVATE ${WEBP_LIBRARIES})
endif()

# ── Optional AVIF decoding in Image ───────────────────────────────────────────
option(KITSUNE_AVIF "Build Image with AVIF decoding (requires libavif with an AV1 decoder such as dav1d)" OFF)

if(KITSUNE_AVIF)
	find_package(PkgConfig REQUIRED)
	pkg_check_modules(AVIF REQUIRED libavif)

	target_compile_definitions(KitsuneEngine PRIVATE KITSUNE_AVIF)
	target_include_directories(KitsuneEngine PRIVATE ${AVIF_INCLUDE_DIRS})
	target_link_libraries(KitsuneEngine PRIVATE ${AVIF_LIBRARIES})
endif()

target_compile_definitions(KitsuneEngine PRIVATE
	KITSUNE_ENGINE_EXPORTS
)

target_include_directories(KitsuneEngine PRIVATE
	"${CMAKE_SOURCE_DIR}"
	"${CMAKE_SOURCE_DIR}/src/engine"
	"${CMAKE_SOURCE_DIR}/src/modules"
	"${CMAKE_SOURCE_DIR}/Lua"
	"${CMAKE_SOURCE_DIR}/msgpack/include"
	"${CMAKE_SOURCE_DIR}/libyaml/include"
	"${CMAKE_SOURCE_DIR}/tomlc99"
)

# Export all symbols by default on Linux (mirrors Windows DLL behaviour).
# Individual symbols that need hiding can be marked explicitly later.
set_target_properties(KitsuneEngine PROPERTIES
	CXX_VISIBILITY_PRESET default
	C_VISIBILITY_PRESET   default
)

target_link_libraries(KitsuneEngine PRIVATE lua_core pthread dl)

# ── kitsune host executable ───────────────────────────────────────────────────
add_executable(kitsune Kitsune/Program.cpp Kitsune/Session.cpp)

target_include_directories(kitsune PRIVATE
	"${CMAKE_SOURCE_DIR}"
	"${CMAKE_SOURCE_DIR}/src/engine"
	"${CMAKE_SOURCE_DIR}/Lua"
	"${CMAKE_SOURCE_DIR}/Kitsune"
)

target_link_libraries(kitsune PRIVATE KitsuneEngine)

# ── ImGui (SDL2 + OpenGL3, Windows and Linux) ─────────────────────────────────
option(KITSUNE_IMGUI "Build with ImGui support (requires SDL2 and OpenGL)" OFF)
if(KITSUNE_IMGUI)
	find_package(OpenGL REQUIRED)

	# ── litehtml (bundled) ────────────────────────────────────────────────────
	set(BUILD_SHARED_LIBS OFF CACHE BOOL "" FORCE)
	add_subdirectory("${CMAKE_SOURCE_DIR}/Kitsune/litehtml" litehtml EXCLUDE_FROM_ALL)
	set_target_properties(litehtml PROPERTIES POSITION_INDEPENDENT_CODE ON)

	# SDL2: use the pre-built binaries in SDL2/ (mirrors the hiredis/postgres pattern).
	# On Linux, fall back to system SDL2 via pkg-config if the local folder is absent.
	if(EXISTS "${CMAKE_SOURCE_DIR}/Kitsune/SDL2/include/SDL.h")
		set(SDL2_INCLUDE_DIRS "${CMAKE_SOURCE_DIR}/Kitsune/SDL2/include")
		if(WIN32)
			set(SDL2_LIBRARIES "${CMAKE_SOURCE_DIR}/Kitsune/SDL2/lib/x64/SDL2.lib"
							   "${CMAKE_SOURCE_DIR}/Kitsune/SDL2/lib/x64/SDL2main.lib")
		else()
			find_library(SDL2_LIB SDL2 PATHS "${CMAKE_SOURCE_DIR}/Kitsune/SDL2/lib" NO_DEFAULT_PATH)
			set(SDL2_LIBRARIES ${SDL2_LIB})
		endif()
	else()
		find_package(PkgConfig REQUIRED)
		pkg_check_modules(SDL2 REQUIRED sdl2)
	endif()

	target_sources(kitsune PRIVATE
		Kitsune/ImguiSession.cpp
		Kitsune/ImguiRenderer.cpp
		Kitsune/ImguiEnums.cpp
		Kitsune/ImguiRenderer_generated.cpp
		Kitsune/ImguiEnums_generated.cpp
		Kitsune/Font.cpp
		Kitsune/ImguiHtml.cpp
		Kitsune/Imgui/imgui.cpp
		Kitsune/Imgui/imgui_draw.cpp
		Kitsune/Imgui/imgui_tables.cpp
		Kitsune/Imgui/imgui_widgets.cpp
		Kitsune/Imgui/imgui_demo.cpp
		Kitsune/Imgui/imgui_impl_sdl2.cpp
		Kitsune/Imgui/imgui_impl_opengl3.cpp
	)

	target_compile_definitions(kitsune PRIVATE KITSUNE_IMGUI)

	target_include_directories(kitsune PRIVATE
		"${CMAKE_SOURCE_DIR}/Kitsune/Imgui"
		"${CMAKE_SOURCE_DIR}/Kitsune/litehtml/include"
		${SDL2_INCLUDE_DIRS}
	)

	target_link_libraries(kitsune PRIVATE
		${SDL2_LIBRARIES}
		OpenGL::GL
		litehtml
	)

	# ── Optional SDL_mixer audio support (requires KITSUNE_IMGUI) ─────────────
	option(KITSUNE_AUDIO "Build with audio support via SDL_mixer (requires KITSUNE_IMGUI)" OFF)
	if(KITSUNE_AUDIO)
		target_sources(kitsune PRIVATE Kitsune/SDLAudio.cpp)
		target_compile_definitions(kitsune PRIVATE KITSUNE_IMGUI)

		if(WIN32)
			# Expect pre-built SDL2_mixer binaries mirroring the SDL2 layout:
			#   Kitsune/SDL2_mixer/include/SDL_mixer.h
			#   Kitsune/SDL2_mixer/lib/x64/SDL2_mixer.lib
			if(EXISTS "${CMAKE_SOURCE_DIR}/Kitsune/SDL2_mixer/include/SDL_mixer.h")
				target_include_directories(kitsune PRIVATE
					"${CMAKE_SOURCE_DIR}/Kitsune/SDL2_mixer/include")
				target_link_libraries(kitsune PRIVATE
					"${CMAKE_SOURCE_DIR}/Kitsune/SDL2_mixer/lib/x64/SDL2_mixer.lib")
			else()
				message(FATAL_ERROR
					"KITSUNE_AUDIO requires SDL2_mixer. "
					"Place SDL_mixer.h under Kitsune/SDL2_mixer/include/ and "
					"SDL2_mixer.lib under Kitsune/SDL2_mixer/lib/x64/.")
			endif()
		else()
			find_package(PkgConfig REQUIRED)
			pkg_check_modules(SDL2_MIXER REQUIRED SDL2_mixer)
			target_include_directories(kitsune PRIVATE ${SDL2_MIXER_INCLUDE_DIRS})
			target_link_libraries(kitsune PRIVATE ${SDL2_MIXER_LINK_LIBRARIES})
		endif()
	endif()
endif()
