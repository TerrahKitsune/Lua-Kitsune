using KitsuneNet;
using Shouldly;
using Xunit;

namespace KitsuneNet.Tests
{
    // See KitsuneEngineTests for why both classes share a single collection.
    [Collection("KitsuneSequential")]

    /// <summary>
    /// Tests for the non-module global functions in the Kitsune Lua environment.
    /// Covers: UUID, CRC32/64, Time, Runtime, GetMemory, GlobalMemoryStatus,
    /// string.equal, setenv/getenv, table.first/select, system queries,
    /// BencodeDecode, GetLastError, c global, clipboard, registry, and more.
    /// </summary>
    public sealed class KitsuneUtilTests
    {
        // Helper Lua prologue shared by all socket-simulation tests.
        private const string SocketPrologue =
            "local OPEN, CLOSE, READ, CAP_READ = 0, 1, 2, 1\n";

        // Lua deep-equality helper shared by the Toml tests.
        private const string DeepEq = @"
            local function deq(a, b)
                if type(a) ~= type(b) then return false end
                if type(a) ~= 'table' then return a == b end
                for k, v in pairs(a) do
                    if not deq(v, b[k]) then return false end
                end
                for k in pairs(b) do
                    if a[k] == nil then return false end
                end
                return true
            end
        ";

        private const string RunCoroutine = @"
            local function run(fn)
                local co = coroutine.create(fn)
                local ok, err = coroutine.resume(co)
                while ok and coroutine.status(co) ~= 'dead' do
                    ok, err = coroutine.resume(co)
                end
                if not ok then error(err, 2) end
            end
        ";

        // Lua function-backend stream that yields once per chunk via Sleep(0)
        // and supports CAP_READ only (no seek).
        private const string MakeChunkedStream = @"
            local function makeChunkedStream(chunks)
                local idx, pending = 1, false
                return Stream.New(function(op)
                    if op == 0 then return 1 end
                    if op == 1 then return true end
                    if op == 5 then return pending and 1 or 0 end
                    if op == 8 then return pending end
                    if op == 2 then
                        if idx > #chunks then return nil end
                        if not pending then pending = true; Sleep(0) end
                        pending = false
                        local c = chunks[idx]; idx = idx + 1; return c
                    end
                end)
            end
        ";

        // Directory and file names with characters outside the ANSI code page (plus a
        // surrogate pair), used by the non-ASCII path tests.
        private const string NonAsciiPathSetup = @"
                local sep = package.config:sub(1,1)
                local base = FileSystem.GetTempFileName() .. '_kitsune_\xc5\x81\xe6\xb5\x8b'
                FileSystem.CreateDirectory(base)
                local function path(name) return base .. sep .. name end
                local function cleanup(...)
                    for _, n in ipairs({...}) do FileSystem.Delete(path(n)) end
                    FileSystem.RemoveDirectory(base)
                end
        ";

        // UUID
        [Fact]
        public async Task UUID_HasStandardFormat()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local id = tostring(Identifier.NewUUID())
                return type(id) .. '|' .. #id .. '|' .. id:sub(9,9) .. '|' .. id:sub(14,14)
                    .. '|' .. id:sub(19,19) .. '|' .. id:sub(24,24)
            ");
            r.String.ShouldBe("string|36|-|-|-|-");
        }

        [Fact]
        public async Task UUID_ConsecutiveCalls_AreDistinct()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return tostring(tostring(Identifier.NewUUID()) ~= tostring(Identifier.NewUUID()))");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task UUID_IsVersion4()
        {
            using KitsuneEngine engine = new();

            // The 15th character (the version nibble, after two hyphens) must be '4'.
            LuaValue r = await engine.ExecuteStringAsync("return tostring(Identifier.NewUUID()):sub(15,15)");
            r.String.ShouldBe("4");
        }

        [Fact]
        public async Task UUID_HasRfc4122Variant()
        {
            using KitsuneEngine engine = new();

            // Variant bits 10xx: the 20th character must be 8, 9, a, or b.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local c = tostring(Identifier.NewUUID()):sub(20,20)
                return tostring(c == '8' or c == '9' or c == 'a' or c == 'b')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task UUID_ContainsOnlyHexAndDashes()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local id = tostring(Identifier.NewUUID())
                return tostring(id:match('^%x%x%x%x%x%x%x%x%-%x%x%x%x%-%x%x%x%x%-%x%x%x%x%-%x%x%x%x%x%x%x%x%x%x%x%x$') ~= nil)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task UUID_BinaryReturnIs16Bytes()
        {
            using KitsuneEngine engine = new();

            LuaValue r = await engine.ExecuteStringAsync(@"
                local bin = Identifier.NewUUID():AsBytes()
                return type(bin) .. '|' .. #bin
            ");
            r.String.ShouldBe("string|16");
        }

        [Fact]
        public async Task UUID_BinaryVersionNibbleIs4()
        {
            using KitsuneEngine engine = new();

            // Byte 7 (1-based): high nibble must be 0x4.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local b = Identifier.NewUUID():AsBytes():byte(7)
                return tostring(b >> 4 == 4)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task UUID_BinaryVariantBitsAreRfc4122()
        {
            using KitsuneEngine engine = new();

            // Byte 9 (1-based): top two bits must be 10xxxxxx (0x80–0xBF).
            LuaValue r = await engine.ExecuteStringAsync(@"
                local b = Identifier.NewUUID():AsBytes():byte(9)
                return tostring(b & 0xC0 == 0x80)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task UUID_StringMatchesBinaryEncoding()
        {
            using KitsuneEngine engine = new();

            // The string representation must round-trip consistently with the binary bytes.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local id = Identifier.NewUUID()
                local str = tostring(id)
                local bin = id:AsBytes()
                local hex = str:gsub('-', '')
                local rebuilt = ''
                for i = 1, 16 do
                    rebuilt = rebuilt .. string.format('%02x', bin:byte(i))
                end
                return tostring(hex == rebuilt)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task UUID_Large_Sample_AllDistinct()
        {
            using KitsuneEngine engine = new();

            // Probabilistically verify uniqueness across 1000 generations.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local seen = {}
                for i = 1, 1000 do
                    local id = tostring(Identifier.NewUUID())
                    if seen[id] then return 'false' end
                    seen[id] = true
                end
                return 'true'
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task UUID_GetType_ReturnsUUID()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return Identifier.NewUUID():GetType()");
            r.String.ShouldBe("UUID");
        }

        [Fact]
        public async Task UUID_AsString_MatchesToString()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local id = Identifier.NewUUID()
                return tostring(id:AsString() == tostring(id))
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task UUID_IsEmpty_ReturnsFalseForNewUUID()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return tostring(Identifier.NewUUID():IsEmpty())");
            r.String.ShouldBe("false");
        }

        [Fact]
        public async Task UUID_IsEmpty_ReturnsTrueForAllZeroBytes()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local id = Identifier.FromBytes(string.rep('\0', 16))
                return tostring(id:IsEmpty())
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task UUID_IsEmpty_ReturnsFalseWhenAnyByteNonZero()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local id = Identifier.FromBytes(string.rep('\0', 15) .. '\1')
                return tostring(id:IsEmpty())
            ");
            r.String.ShouldBe("false");
        }

        // OID
        [Fact]
        public async Task OID_HasStandardFormat()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local id = tostring(Identifier.NewOID())
                return type(id) .. '|' .. #id
            ");
            r.String.ShouldBe("string|24");
        }

        [Fact]
        public async Task OID_ContainsOnlyHexChars()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local id = tostring(Identifier.NewOID())
                return tostring(id:match('^%x+$') ~= nil) .. '|' .. #id
            ");
            r.String.ShouldBe("true|24");
        }

        [Fact]
        public async Task OID_GetType_ReturnsOID()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return Identifier.NewOID():GetType()");
            r.String.ShouldBe("OID");
        }

        [Fact]
        public async Task OID_AsBytes_Is12Bytes()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local b = Identifier.NewOID():AsBytes()
                return type(b) .. '|' .. #b
            ");
            r.String.ShouldBe("string|12");
        }

        [Fact]
        public async Task OID_AsString_MatchesToString()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local id = Identifier.NewOID()
                return tostring(id:AsString() == tostring(id))
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task OID_ConsecutiveCalls_AreDistinct()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return tostring(tostring(Identifier.NewOID()) ~= tostring(Identifier.NewOID()))");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task OID_TimestampBytes_AreReasonable()
        {
            using KitsuneEngine engine = new();

            // First 4 bytes are big-endian Unix seconds; must be a plausible timestamp.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local b = Identifier.NewOID():AsBytes()
                local ts = b:byte(1) * 16777216 + b:byte(2) * 65536 + b:byte(3) * 256 + b:byte(4)
                return 'ts>1700000000=' .. tostring(ts > 1700000000) .. '|ts<4000000000=' .. tostring(ts < 4000000000)
            ");
            r.String.ShouldBe("ts>1700000000=true|ts<4000000000=true");
        }

        [Fact]
        public async Task OID_IsEmpty_ReturnsFalseForNewOID()
        {
            using KitsuneEngine engine = new();

            // NewOID always has a non-zero timestamp, so it is never empty.
            LuaValue r = await engine.ExecuteStringAsync("return tostring(Identifier.NewOID():IsEmpty())");
            r.String.ShouldBe("false");
        }

        [Fact]
        public async Task OID_IsEmpty_ReturnsTrueForAllZeroBytes()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local id = Identifier.FromBytes(string.rep('\0', 12))
                return tostring(id:IsEmpty())
            ");
            r.String.ShouldBe("true");
        }

        // Identifier (FromString)
        [Fact]
        public async Task Identifier_FromString_UUID_RoundTrips()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local id  = Identifier.NewUUID()
                local id2 = Identifier.FromString(tostring(id))
                return tostring(id == id2)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Identifier_FromString_UUID_PreservesType()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                return Identifier.FromString(tostring(Identifier.NewUUID())):GetType()
            ");
            r.String.ShouldBe("UUID");
        }

        [Fact]
        public async Task Identifier_FromString_OID_RoundTrips()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local id  = Identifier.NewOID()
                local id2 = Identifier.FromString(tostring(id))
                return tostring(id == id2)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Identifier_FromString_OID_PreservesType()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                return Identifier.FromString(tostring(Identifier.NewOID())):GetType()
            ");
            r.String.ShouldBe("OID");
        }

        [Fact]
        public async Task Identifier_FromString_InvalidFormat_ReturnsNil()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return tostring(Identifier.FromString('not-valid-at-all') == nil)");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Identifier_FromString_InvalidOIDHex_ReturnsNil()
        {
            using KitsuneEngine engine = new();

            // Exactly 24 chars but 'z' is not a valid hex digit.
            LuaValue r = await engine.ExecuteStringAsync("return tostring(Identifier.FromString('zzzzzzzzzzzzzzzzzzzzzzzz') == nil)");
            r.String.ShouldBe("true");
        }

        // Identifier (FromBytes)
        [Fact]
        public async Task Identifier_FromBytes_UUID_RoundTrips()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local id  = Identifier.NewUUID()
                local id2 = Identifier.FromBytes(id:AsBytes())
                return tostring(id == id2)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Identifier_FromBytes_16Bytes_TypeIsUUID()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local id = Identifier.FromBytes(string.rep('\0', 16))
                return tostring(id ~= nil) .. '|' .. tostring(id and id:GetType())
            ");
            r.String.ShouldBe("true|UUID");
        }

        [Fact]
        public async Task Identifier_FromBytes_OID_RoundTrips()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local id  = Identifier.NewOID()
                local id2 = Identifier.FromBytes(id:AsBytes())
                return tostring(id == id2)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Identifier_FromBytes_12Bytes_TypeIsOID()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local id = Identifier.FromBytes(string.rep('\0', 12))
                return tostring(id ~= nil) .. '|' .. tostring(id and id:GetType())
            ");
            r.String.ShouldBe("true|OID");
        }

        [Fact]
        public async Task Identifier_FromBytes_WrongLength_ReturnsNil()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                return tostring(Identifier.FromBytes(string.rep('\0', 8)) == nil)
            ");
            r.String.ShouldBe("true");
        }

        // Identifier (Equality)
        [Fact]
        public async Task Identifier_Eq_DifferentUUID_IsFalse()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return tostring(Identifier.NewUUID() == Identifier.NewUUID())");
            r.String.ShouldBe("false");
        }

        [Fact]
        public async Task Identifier_Eq_DifferentTypes_IsFalse()
        {
            using KitsuneEngine engine = new();

            // 16 zero bytes → UUID; 12 zero bytes → OID; different types, not equal.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local uuid = Identifier.FromBytes(string.rep('\0', 16))
                local oid  = Identifier.FromBytes(string.rep('\0', 12))
                return tostring(uuid == oid)
            ");
            r.String.ShouldBe("false");
        }

        // Identifier (IsEmpty)
        [Fact]
        public async Task Identifier_IsEmpty_EmptyUUID_IsTrue()
        {
            using KitsuneEngine engine = new();

            // 00000000-0000-0000-0000-000000000000 (Guid.Empty equivalent)
            LuaValue r = await engine.ExecuteStringAsync(@"
                local id = Identifier.FromString('00000000-0000-0000-0000-000000000000')
                return tostring(id:IsEmpty())
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Identifier_IsEmpty_EmptyOID_IsTrue()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local id = Identifier.FromString('000000000000000000000000')
                return tostring(id:IsEmpty())
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Identifier_IsEmpty_NonZeroUUID_IsFalse()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local id = Identifier.FromString('00000000-0000-0000-0000-000000000001')
                return tostring(id:IsEmpty())
            ");
            r.String.ShouldBe("false");
        }

        [Fact]
        public async Task Identifier_IsEmpty_NonZeroOID_IsFalse()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local id = Identifier.FromString('000000000000000000000001')
                return tostring(id:IsEmpty())
            ");
            r.String.ShouldBe("false");
        }

        // Json encoding of Identifier
        [Fact]
        public async Task Json_Encode_Identifier_UUID_ProducesJsonString()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local id = Identifier.NewUUID()
                local encoded = Json.New():Encode(id)
                return tostring(encoded == '""' .. tostring(id) .. '""')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Json_Encode_Identifier_OID_ProducesJsonString()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local id = Identifier.NewOID()
                local encoded = Json.New():Encode(id)
                return tostring(encoded == '""' .. tostring(id) .. '""')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Json_Encode_IdentifierInTable_RoundTripsAsString()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local id  = Identifier.NewUUID()
                local str = tostring(id)
                local j   = Json.New()
                local t   = j:Decode(j:Encode({id = id}))
                return tostring(t.id == str)
            ");
            r.String.ShouldBe("true");
        }

        // DateTime
        [Fact]
        public async Task DateTime_UtcNow_IsUserdata()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return type(DateTime.UtcNow())");
            r.String.ShouldBe("userdata");
        }

        [Fact]
        public async Task DateTime_Now_IsUserdata()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return type(DateTime.Now())");
            r.String.ShouldBe("userdata");
        }

        [Fact]
        public async Task DateTime_UtcNow_ToStringIsIso8601()
        {
            using KitsuneEngine engine = new();

            // UTC tostring ends with 'Z'.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = tostring(DateTime.UtcNow())
                return 'len>=24=' .. tostring(#s >= 24) .. '|last=' .. s:sub(-1)
            ");
            r.String.ShouldBe("len>=24=true|last=Z");
        }

        [Fact]
        public async Task DateTime_New_ComponentsRoundTrip()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local dt = DateTime.New(2024, 3, 15, 10, 30, 45, 123, 0)
                return table.concat({dt:Year(), dt:Month(), dt:Day(), dt:Hour(), dt:Minute(), dt:Second(), dt:Millisecond()}, '|')
            ");
            r.String.ShouldBe("2024|3|15|10|30|45|123");
        }

        [Fact]
        public async Task DateTime_New_DateOnly_TimeDefaultsToMidnight()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local dt = DateTime.New(2024, 1, 1)
                return table.concat({dt:Hour(), dt:Minute(), dt:Second(), dt:Millisecond()}, '|')
            ");
            r.String.ShouldBe("0|0|0|0");
        }

        [Fact]
        public async Task DateTime_FromUnixSeconds_RoundTrips()
        {
            using KitsuneEngine engine = new();

            // Unix 0 = 1970-01-01T00:00:00.000Z
            LuaValue r = await engine.ExecuteStringAsync(@"
                local dt = DateTime.FromUnixSeconds(0)
                return table.concat({dt:Year(), dt:Month(), dt:Day(), dt:Hour()}, '|')
            ");
            r.String.ShouldBe("1970|1|1|0");
        }

        [Fact]
        public async Task DateTime_FromUnixMilliseconds_RoundTrips()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local dt = DateTime.FromUnixMilliseconds(0)
                return table.concat({dt:Year(), dt:Month(), dt:Day()}, '|')
            ");
            r.String.ShouldBe("1970|1|1");
        }

        [Fact]
        public async Task DateTime_UnixSeconds_MatchesKnownEpoch()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local dt = DateTime.FromUnixSeconds(0)
                return tostring(dt:UnixSeconds() == 0)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task DateTime_UnixMilliseconds_MatchesKnownEpoch()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local dt = DateTime.FromUnixMilliseconds(1000)
                return tostring(dt:UnixMilliseconds() == 1000)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task DateTime_Parse_ValidIso8601_RoundTrips()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s  = '2024-03-15T10:30:45.123Z'
                local dt = DateTime.Parse(s)
                return tostring(dt ~= nil) .. '|' .. table.concat({dt:Year(), dt:Month(), dt:Day(), dt:Hour(), dt:Minute(), dt:Second(), dt:Millisecond()}, '|')
            ");
            r.String.ShouldBe("true|2024|3|15|10|30|45|123");
        }

        [Fact]
        public async Task DateTime_Parse_WithOffset_UtcTicksCorrect()
        {
            using KitsuneEngine engine = new();

            // 12:00:00+02:00 == 10:00:00 UTC
            LuaValue r = await engine.ExecuteStringAsync(@"
                local dt  = DateTime.Parse('2024-06-01T12:00:00.000+02:00')
                local utc = dt:ToUtc()
                return utc:Hour() .. '|' .. utc:OffsetMinutes()
            ");
            r.String.ShouldBe("10|0");
        }

        [Fact]
        public async Task DateTime_Parse_InvalidString_ReturnsNil()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return tostring(DateTime.Parse('not a date') == nil)");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task DateTime_Parse_DateOnly_TimeDefaultsToMidnight()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local dt = DateTime.Parse('2024-07-04')
                return tostring(dt ~= nil) .. '|' .. dt:Hour() .. '|' .. dt:Minute() .. '|' .. dt:Second()
            ");
            r.String.ShouldBe("true|0|0|0");
        }

        [Fact]
        public async Task DateTime_ToUtc_ClearsOffset()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local dt  = DateTime.New(2024, 1, 1, 12, 0, 0, 0, 120)
                local utc = dt:ToUtc()
                return utc:OffsetMinutes() .. '|' .. utc:Hour()
            ");
            r.String.ShouldBe("0|10");
        }

        [Fact]
        public async Task DateTime_ToLocal_PreservesTheInstant()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local dt = DateTime.New(2024, 1, 1, 12, 0, 0, 0, 120)
                local local_ = dt:ToLocal()
                return dt:UnixMilliseconds() .. '|' .. local_:UnixMilliseconds()
                    .. '|' .. tostring(dt == local_)
                    .. '|' .. local_:ToUtc():UnixMilliseconds()
            ");
            r.String.ShouldBe("1704103200000|1704103200000|true|1704103200000");
        }

        [Fact]
        public async Task DateTime_ToLocal_UsesTheSystemOffsetOfNow()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local offset = DateTime.UtcNow():ToLocal():OffsetMinutes()
                return tostring(offset == DateTime.Now():OffsetMinutes())
                    .. '|' .. tostring(offset >= -840 and offset <= 840)
            ");
            r.String.ShouldBe("true|true");
        }

        [Fact]
        public async Task DateTime_ToLocal_DisplaysSameWallClockAsToOffset()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local utc = DateTime.FromUnixMilliseconds(1700000000123)
                local local_ = utc:ToLocal()
                return tostring(tostring(local_) == tostring(utc:ToOffset(local_:OffsetMinutes())))
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task DateTime_ToLocal_IsIdempotentAndLeavesSourceUnchanged()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local dt = DateTime.New(2024, 1, 1, 12, 0, 0, 0, 120)
                local once = dt:ToLocal()
                local twice = once:ToLocal()
                return tostring(twice:OffsetMinutes() == once:OffsetMinutes())
                    .. '|' .. tostring(twice:UnixMilliseconds() == once:UnixMilliseconds())
                    .. '|' .. dt:OffsetMinutes()
            ");
            r.String.ShouldBe("true|true|120");
        }

        [Fact]
        public async Task DateTime_ToLocal_NotADateTime_Throws()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local ok, err = pcall(DateTime.UtcNow().ToLocal, 5)
                return tostring(ok) .. '|' .. tostring(err):match('DATETIME expected')
            ");
            r.String.ShouldBe("false|DATETIME expected");
        }

        [Fact]
        public async Task DateTime_ToOffset_ChangesDisplayedHour()
        {
            using KitsuneEngine engine = new();

            // UTC noon → +05:30 = 17:30
            LuaValue r = await engine.ExecuteStringAsync(@"
                local utc  = DateTime.New(2024, 1, 1, 12, 0, 0, 0, 0)
                local ist  = utc:ToOffset(330)
                return ist:Hour() .. '|' .. ist:Minute() .. '|' .. ist:OffsetMinutes()
            ");
            r.String.ShouldBe("17|30|330");
        }

        [Fact]
        public async Task DateTime_AddSeconds_ProducesCorrectResult()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local dt  = DateTime.New(2024, 1, 1, 0, 0, 50, 0, 0)
                local dt2 = dt:AddSeconds(20)
                return dt2:Minute() .. '|' .. dt2:Second()
            ");
            r.String.ShouldBe("1|10");
        }

        [Fact]
        public async Task DateTime_AddDays_AdvancesDate()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local dt  = DateTime.New(2024, 1, 30, 0, 0, 0, 0, 0)
                local dt2 = dt:AddDays(3)
                return dt2:Month() .. '|' .. dt2:Day()
            ");
            r.String.ShouldBe("2|2");
        }

        [Fact]
        public async Task DateTime_AddHours_WrapsDay()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local dt  = DateTime.New(2024, 1, 1, 23, 0, 0, 0, 0)
                local dt2 = dt:AddHours(2)
                return dt2:Day() .. '|' .. dt2:Hour()
            ");
            r.String.ShouldBe("2|1");
        }

        [Fact]
        public async Task DateTime_AddMilliseconds_IncrementsMs()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local dt  = DateTime.New(2024, 1, 1, 0, 0, 0, 900, 0)
                local dt2 = dt:AddMilliseconds(200)
                return dt2:Second() .. '|' .. dt2:Millisecond()
            ");
            r.String.ShouldBe("1|100");
        }

        [Fact]
        public async Task DateTime_Eq_SameInstant_IsTrue()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local a = DateTime.FromUnixSeconds(1000000)
                local b = DateTime.FromUnixSeconds(1000000)
                return tostring(a == b)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task DateTime_Eq_DifferentOffsetSameInstant_IsTrue()
        {
            using KitsuneEngine engine = new();

            // Same UTC ticks, different display offsets → equal.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local a = DateTime.FromUnixSeconds(0, 0)
                local b = DateTime.FromUnixSeconds(0, 60)
                return tostring(a == b)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task DateTime_Lt_EarlierIsBefore()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local a = DateTime.FromUnixSeconds(1000)
                local b = DateTime.FromUnixSeconds(2000)
                return tostring(a < b) .. '|' .. tostring(b < a)
            ");
            r.String.ShouldBe("true|false");
        }

        [Fact]
        public async Task DateTime_Sub_ReturnsTimeSpan()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local a = DateTime.FromUnixSeconds(5000)
                local b = DateTime.FromUnixSeconds(3000)
                local ts = a - b
                return type(ts) .. '|' .. string.format('%.3f', ts:TotalSeconds())
            ");
            r.String.ShouldBe("userdata|2000.000");
        }

        [Fact]
        public async Task DateTime_DayOfWeek_KnownDate()
        {
            using KitsuneEngine engine = new();

            // 2024-01-01 was a Monday (.NET DayOfWeek = 1)
            LuaValue r = await engine.ExecuteStringAsync(@"
                local dt = DateTime.New(2024, 1, 1, 0, 0, 0, 0, 0)
                return tostring(dt:DayOfWeek() == 1)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task DateTime_IsEmpty_ZeroTicks_IsTrue()
        {
            using KitsuneEngine engine = new();

            // FromUnixSeconds(0) has ticks == DT_UNIX_EPOCH_TICKS (non-zero),
            // so we construct the empty sentinel via Parse of epoch 0001-01-01.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local dt = DateTime.Parse('0001-01-01T00:00:00.000Z')
                return tostring(dt:IsEmpty())
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task DateTime_IsEmpty_NormalDate_IsFalse()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return tostring(DateTime.UtcNow():IsEmpty())");
            r.String.ShouldBe("false");
        }

        [Fact]
        public async Task DateTime_Format_StrftimePattern()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local dt = DateTime.New(2024, 6, 15, 0, 0, 0, 0, 0)
                local s  = dt:Format('%Y-%m-%d')
                return tostring(s == '2024-06-15')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task DateTime_AsString_MatchesToString()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local dt = DateTime.UtcNow()
                return tostring(dt:AsString() == tostring(dt))
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task DateTime_UtcNow_UnixSecondsIsReasonable()
        {
            using KitsuneEngine engine = new();

            // Unix seconds must be > 2024-01-01 (1704067200) and < 2100-01-01 (4102444800)
            LuaValue r = await engine.ExecuteStringAsync(@"
                local ts = DateTime.UtcNow():UnixSeconds()
                return 'ts>1704067200=' .. tostring(ts > 1704067200) .. '|ts<4102444800=' .. tostring(ts < 4102444800)
            ");
            r.String.ShouldBe("ts>1704067200=true|ts<4102444800=true");
        }

        [Fact]
        public async Task DateTime_Json_Encode_ProducesIso8601String()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local dt  = DateTime.New(2024, 3, 15, 10, 30, 45, 0, 0)
                local enc = Json.New():Encode(dt)
                return tostring(enc == '""2024-03-15T10:30:45.000Z""')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task DateTime_Json_EncodeInTable_RoundTripsAsString()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local dt  = DateTime.New(2024, 3, 15, 10, 30, 45, 0, 0)
                local j   = Json.New()
                local t   = j:Decode(j:Encode({ts = dt}))
                return tostring(t.ts == tostring(dt))
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task DateTime_AddMinutes_ChangesTime()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local dt  = DateTime.New(2024, 1, 1, 12, 45, 0, 0, 0)
                local dt2 = dt:AddMinutes(30)
                return dt2:Hour() .. '|' .. dt2:Minute()
            ");
            r.String.ShouldBe("13|15");
        }

        [Fact]
        public async Task DateTime_LeapYear_Feb29_Valid()
        {
            using KitsuneEngine engine = new();

            // 2024 is a leap year
            LuaValue r = await engine.ExecuteStringAsync(@"
                local dt = DateTime.New(2024, 2, 29)
                return dt:Month() .. '|' .. dt:Day()
            ");
            r.String.ShouldBe("2|29");
        }

        [Fact]
        public async Task DateTime_Parse_SqlDatetimeFormat()
        {
            using KitsuneEngine engine = new();

            // MySQL/Postgres often return "YYYY-MM-DD HH:MM:SS" (space separator, no offset)
            LuaValue r = await engine.ExecuteStringAsync(@"
                local dt = DateTime.Parse('2024-03-15 10:30:45')
                return tostring(dt ~= nil) .. '|' .. dt:Year() .. '|' .. dt:Hour() .. '|' .. dt:Minute()
            ");
            r.String.ShouldBe("true|2024|10|30");
        }

        // CRC32
        [Fact]
        public async Task CRC32_ReturnsInteger()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return math.type(CRC32('hello')) .. ':' .. string.format('%x', CRC32('123456789'))");
            r.String.ShouldBe("integer:cbf43926");
        }

        // Decimal
        [Fact]
        public async Task Decimal_FromString_IsUserdata()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return type(Decimal.FromString('123.456'))");
            r.String.ShouldBe("userdata");
        }

        [Fact]
        public async Task Decimal_FromString_InvalidReturnsNil()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return tostring(Decimal.FromString('abc') == nil)");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Decimal_ToString_MatchesToString()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local d = Decimal.FromString('123.456')
                return tostring(d:ToString() == tostring(d))
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Decimal_RoundTrips_ThroughString()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = '9999999999999999999999999999999999'
                local d = Decimal.FromString(s)
                return tostring(tostring(d) == s)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Decimal_Negative_RoundTrips()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local d = Decimal.FromString('-123.456')
                return tostring(tostring(d) == '-123.456')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Decimal_Scale_ReturnsDecimalDigits()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return Decimal.FromString('123.456'):Scale()");
            r.Int64.ShouldBe(3);
        }

        [Fact]
        public async Task Decimal_IsEmpty_ZeroIsTrue()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return tostring(Decimal.Zero():IsEmpty())");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Decimal_IsEmpty_NonZeroIsFalse()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return tostring(Decimal.FromString('0.001'):IsEmpty())");
            r.String.ShouldBe("false");
        }

        [Fact]
        public async Task Decimal_IsNegative_PositiveIsFalse()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return tostring(Decimal.FromString('1'):IsNegative())");
            r.String.ShouldBe("false");
        }

        [Fact]
        public async Task Decimal_IsNegative_NegativeIsTrue()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return tostring(Decimal.FromString('-1'):IsNegative())");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Decimal_Abs_RemovesSign()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local d = Decimal.FromString('-99.9'):Abs()
                return tostring(d:IsNegative()) .. '|' .. tostring(d)
            ");
            r.String.ShouldBe("false|99.9");
        }

        [Fact]
        public async Task Decimal_Add_WholeNumbers()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local a = Decimal.FromString('100')
                local b = Decimal.FromString('23')
                return tostring(tostring(a + b) == '123')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Decimal_Add_FractionalAlignsScales()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local a = Decimal.FromString('1.1')
                local b = Decimal.FromString('2.20')
                return tostring(tostring(a + b) == '3.30')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Decimal_Sub_ProducesCorrectResult()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local a = Decimal.FromString('10.00')
                local b = Decimal.FromString('3.75')
                return tostring(tostring(a - b) == '6.25')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Decimal_Sub_NegativeResult()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local a = Decimal.FromString('3')
                local b = Decimal.FromString('10')
                return tostring(tostring(a - b) == '-7')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Decimal_Mul_WholeNumbers()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local a = Decimal.FromString('12')
                local b = Decimal.FromString('12')
                return tostring(tostring(a * b) == '144')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Decimal_Mul_Fractional()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local a = Decimal.FromString('1.5')
                local b = Decimal.FromString('2.0')
                return tostring(tostring(a * b) == '3.00')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Decimal_Unm_NegatesValue()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local d = -Decimal.FromString('42.5')
                return tostring(d:IsNegative()) .. '|' .. tostring(d)
            ");
            r.String.ShouldBe("true|-42.5");
        }

        [Fact]
        public async Task Decimal_Eq_SameValue_IsTrue()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local a = Decimal.FromString('1.50')
                local b = Decimal.FromString('1.50')
                return tostring(a == b)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Decimal_Eq_DifferentValue_IsFalse()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                return tostring(Decimal.FromString('1') == Decimal.FromString('2'))
            ");
            r.String.ShouldBe("false");
        }

        [Fact]
        public async Task Decimal_Lt_SmallerIsLess()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local a = Decimal.FromString('1.0')
                local b = Decimal.FromString('2.0')
                return tostring(a < b) .. '|' .. tostring(b < a)
            ");
            r.String.ShouldBe("true|false");
        }

        [Fact]
        public async Task Decimal_Round_HalfUp()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local d = Decimal.FromString('1.235'):Round(2)
                return tostring(tostring(d) == '1.24')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Decimal_Truncate_RemovesDigits()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local d = Decimal.FromString('1.999'):Truncate(2)
                return tostring(tostring(d) == '1.99')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Decimal_ToNumber_LossyConversion()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local n = Decimal.FromString('3.14'):ToNumber()
                return math.type(n) .. '|n>3.13=' .. tostring(n > 3.13) .. '|n<3.15=' .. tostring(n < 3.15)
            ");
            r.String.ShouldBe("float|n>3.13=true|n<3.15=true");
        }

        [Fact]
        public async Task Decimal_Json_EncodesAsNumber()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local d   = Decimal.FromString('99.95')
                local enc = Json.New():Encode(d)
                return tostring(enc == '99.95')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Decimal_Json_InTable_RoundTripsAsNumber()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local d = Decimal.FromString('12.34')
                local j = Json.New()
                local t = j:Decode(j:Encode({price = d}))
                return tostring(t.price == 12.34)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Decimal_FromNumber_RoundTrips()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local d = Decimal.FromNumber(42.0)
                return tostring(d ~= nil) .. '|' .. tostring(d and d:ToNumber())
            ");
            r.String.ShouldBe("true|42.0");
        }

        [Fact]
        public async Task Decimal_Div_Basic()
        {
            using KitsuneEngine engine = new();

            // 1 / 4 = 0.25
            LuaValue r = await engine.ExecuteStringAsync(@"
                local a = Decimal.FromString('1')
                local b = Decimal.FromString('4')
                local d = a / b
                return tostring(tostring(d:Round(2)) == '0.25')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Decimal_Div_ByZero_Errors()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local ok, err = pcall(function()
                    return Decimal.FromString('1') / Decimal.FromString('0')
                end)
                return tostring(ok) .. '|' .. tostring(err ~= nil)
            ");
            r.String.ShouldBe("false|true");
        }

        [Fact]
        public async Task Decimal_MulMethod_AddsScalesOfOperands()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local D = Decimal.FromString
                return tostring(D('1.5'):Mul(2))
                    .. '|' .. tostring(D('1.5'):Mul(D('2.5')))
                    .. '|' .. tostring(D('2.50'):Mul(D('4.0')))
            ");
            r.String.ShouldBe("3.0|3.75|10.000");
        }

        [Fact]
        public async Task Decimal_MulMethod_AcceptsNumericStringAndLuaNumber()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local D = Decimal.FromString
                return tostring(D('1.5'):Mul('2')) .. '|' .. tostring(D('1.5'):Mul(2.5))
            ");
            r.String.ShouldBe("3.0|3.75");
        }

        [Fact]
        public async Task Decimal_MulMethod_SignRules()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local D = Decimal.FromString
                return tostring(D('-1.5'):Mul(D('2')))
                    .. '|' .. tostring(D('-1.5'):Mul(D('-2')))
                    .. '|' .. tostring(D('0'):Mul(D('-5')))
                    .. '|' .. tostring(D('0'):Mul(D('-5')):IsNegative())
            ");
            r.String.ShouldBe("-3.0|3.0|0|false");
        }

        [Fact]
        public async Task Decimal_MulMethod_NonNumericOperand_Throws()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local ok, err = pcall(function() return Decimal.FromString('1'):Mul({}) end)
                return tostring(ok) .. '|' .. tostring(err):match('Decimal expected for multiplication')
            ");
            r.String.ShouldBe("false|Decimal expected for multiplication");
        }

        [Fact]
        public async Task Decimal_DivMethod_TruncatesToTenExtraDecimalPlaces()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local D = Decimal.FromString
                return tostring(D('1'):Div(D('3')))
                    .. '|' .. tostring(D('6'):Div(D('3')))
                    .. '|' .. tostring(D('10'):Div('4'))
            ");
            r.String.ShouldBe("0.3333333333|2.0000000000|2.5000000000");
        }

        [Fact]
        public async Task Decimal_DivMethod_ScaleGrowsWithDividendScale()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local D = Decimal.FromString
                return tostring(D('-7.5'):Div(2))
                    .. '|' .. tostring(D('-0.5'):Div(D('0.25')))
                    .. '|' .. tostring(D('0'):Div(5))
            ");
            r.String.ShouldBe("-3.75000000000|-2.0000000000|0.0000000000");
        }

        [Fact]
        public async Task Decimal_DivMethod_ByZero_ThrowsWithMessage()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local ok, err = pcall(function() return Decimal.FromString('1'):Div(0) end)
                return tostring(ok) .. '|' .. tostring(err):match('Decimal division by zero')
            ");
            r.String.ShouldBe("false|Decimal division by zero");
        }

        [Fact]
        public async Task Decimal_DivMethod_NonNumericOperand_Throws()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local ok, err = pcall(function() return Decimal.FromString('1'):Div({}) end)
                return tostring(ok) .. '|' .. tostring(err):match('Decimal expected for division')
            ");
            r.String.ShouldBe("false|Decimal expected for division");
        }

        [Fact]
        public async Task Decimal_Precision_CountsSignificantDigits()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local D = Decimal.FromString
                return D('123.456'):Precision()
                    .. '|' .. D('100'):Precision()
                    .. '|' .. D('-12.50'):Precision()
                    .. '|' .. D('0.10'):Precision()
                    .. '|' .. D('1234567890123456789012345678901234'):Precision()
            ");
            r.String.ShouldBe("6|3|4|2|34");
        }

        [Fact]
        public async Task Decimal_Precision_ReturnsIntegerAndIgnoresSign()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local p = Decimal.FromString('-99.9'):Precision()
                return math.type(p) .. '|' .. p
            ");
            r.String.ShouldBe("integer|3");
        }

        [Fact]
        public async Task Decimal_Precision_GrowsWithMultiplicationOfOperands()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local D = Decimal.FromString
                local product = D('123.456') * D('0.001')
                return tostring(product) .. '|' .. product:Precision()
            ");
            r.String.ShouldBe("0.123456|6");
        }

        [Fact]
        public async Task Decimal_Mod_Basic()
        {
            using KitsuneEngine engine = new();

            // 10 mod 3 = 1
            LuaValue r = await engine.ExecuteStringAsync(@"
                local a = Decimal.FromString('10')
                local b = Decimal.FromString('3')
                return tostring(tostring(a % b) == '1')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Decimal_Eq_DifferentScaleSameValue()
        {
            using KitsuneEngine engine = new();

            // 1.50 and 1.5 are numerically equal
            LuaValue r = await engine.ExecuteStringAsync(@"
                local a = Decimal.FromString('1.50')
                local b = Decimal.FromString('1.5')
                return tostring(a == b)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Decimal_Parse_ScientificNotation()
        {
            using KitsuneEngine engine = new();

            // 1.23E+2 = 123
            LuaValue r = await engine.ExecuteStringAsync(@"
                local d = Decimal.FromString('1.23E+2')
                return tostring(tostring(d) == '123')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Decimal_Parse_NegativeScientificNotation()
        {
            using KitsuneEngine engine = new();

            // 1.5E-2 = 0.015
            LuaValue r = await engine.ExecuteStringAsync(@"
                local d = Decimal.FromString('1.5E-2')
                return tostring(tostring(d) == '0.015')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Decimal_Mul_NegativeSign()
        {
            using KitsuneEngine engine = new();

            // -3 * -4 = 12 (positive)
            LuaValue r = await engine.ExecuteStringAsync(@"
                local a = Decimal.FromString('-3')
                local b = Decimal.FromString('-4')
                return tostring(tostring(a * b) == '12')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Decimal_Round_MultipleDigits_RoundsOnFirstDropped()
        {
            using KitsuneEngine engine = new();

            // 1.449 rounded to 1 decimal place: first dropped digit is 4 → round down → 1.4
            LuaValue r = await engine.ExecuteStringAsync(@"
                local d = Decimal.FromString('1.449'):Round(1)
                return tostring(tostring(d) == '1.4')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Decimal_Round_NoLoss_WhenScaleAlreadyCoarser()
        {
            using KitsuneEngine engine = new();

            // Rounding to a scale >= current scale returns identical value
            LuaValue r = await engine.ExecuteStringAsync(@"
                local d = Decimal.FromString('1.5')
                return tostring(tostring(d:Round(3)) == '1.5')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Decimal_FromNumber_LargeInteger_IsExactWithScaleZero()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local d = Decimal.FromNumber(9007199254740993)
                return tostring(d:Scale() == 0) .. ':' .. tostring(d)
            ");
            r.String.ShouldBe("true:9007199254740993");
        }

        [Fact]
        public async Task DateTime_Format_UsesLocalOffset()
        {
            // UTC 2024-01-01 23:00:00 shifted by +02:00 should display as 2024-01-02
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local dt  = DateTime.New(2024, 1, 1, 23, 0, 0, 0, 0)
                local ist = dt:ToOffset(120)
                return tostring(ist:Format('%Y-%m-%d') == '2024-01-02')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task DateTime_New_InvalidDay_Errors()
        {
            // Feb 30 is not a valid date and must raise an error
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local ok, err = pcall(function() return DateTime.New(2024, 2, 30) end)
                return tostring(ok) .. '|' .. tostring(err ~= nil)
            ");
            r.String.ShouldBe("false|true");
        }

        [Fact]
        public async Task DateTime_Parse_ExplicitZ_IgnoresFallbackOffset()
        {
            // A Z-suffixed string is unambiguously UTC; a non-zero fallback must be ignored
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local dt = DateTime.Parse('2024-06-15T12:00:00Z', 120)
                return dt:OffsetMinutes() .. '|' .. dt:Hour()
            ");
            r.String.ShouldBe("0|12");
        }

        [Fact]
        public async Task DateTime_Parse_NoOffset_UsesFallback()
        {
            // A string with no offset indicator should adopt the fallback
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local dt = DateTime.Parse('2024-06-15T12:00:00', 60)
                return dt:OffsetMinutes() .. '|' .. dt:Hour()
            ");
            r.String.ShouldBe("60|12");
        }

        [Fact]
        public async Task Decimal_Div_FractionalDivisor()
        {
            // 1 / 0.5 = 2
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local a = Decimal.FromString('1')
                local b = Decimal.FromString('0.5')
                return tostring(tostring((a / b):Round(0)) == '2')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Decimal_Mod_NegativeDividend()
        {
            // -10 mod 3 = -1 (sign follows dividend)
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local a = Decimal.FromString('-10')
                local b = Decimal.FromString('3')
                return tostring(tostring(a % b) == '-1')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Decimal_Round_ProducesCarryIntoNewDigit()
        {
            // 9.999 rounded to 2 places: 10.00 — carry propagates across the decimal point
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local d = Decimal.FromString('9.999'):Round(2)
                return tostring(tostring(d) == '10.00')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Decimal_Mul_LargeCoefficients_DoesNotOverflow()
        {
            // 999999999 * 999999999 = 999999998000000001; verifies u128_mul128 carry is correct
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local a = Decimal.FromString('999999999')
                local b = Decimal.FromString('999999999')
                return tostring(tostring(a * b) == '999999998000000001')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Decimal_Mul10_LargeValue_DoesNotOverflow()
        {
            // Scale up a number that fills most of the high 64 bits to exercise u128_mul10 with large hi
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local a = Decimal.FromString('99999999999999999999999999999')
                local b = Decimal.FromString('10')
                return tostring(tostring(a * b) == '999999999999999999999999999990')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Decimal_Mul_LargeScales_DoesNotOverflowScale()
        {
            // Both operands have scale 2; result scale must be 4, not a wrapped negative
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local a = Decimal.FromString('1.23')
                local b = Decimal.FromString('4.56')
                local c = a * b
                return c:Scale() .. '|' .. tostring(c)
            ");
            r.String.ShouldBe("4|5.6088");
        }

        [Fact]
        public async Task Decimal_Div_LargeScaleDividend_TargetScaleIsCorrect()
        {
            // Dividend scale=10, divisor scale=0: target_scale must be max(10,0)+10 = 20, not a truncated int16
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local a = Decimal.FromString('1.0000000000')
                local b = Decimal.FromString('3')
                local c = a / b
                return tostring(c:Scale() >= 10)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Decimal_Parse_TooManyFractionalDigits_ReturnsNil()
        {
            // More than 32767 fractional digits must be rejected gracefully
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = '0.' .. string.rep('1', 40000)
                local d = Decimal.FromString(s)
                return tostring(d == nil)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task DateTime_Parse_InvalidOffset_ReturnsNil()
        {
            // An offset larger than +-14:00 (840 min) must be rejected
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local dt = DateTime.Parse('2024-01-01T00:00:00+99:00')
                return tostring(dt == nil)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task DateTime_Format_Yday_IsCorrect()
        {
            // March 1 in a leap year (2024) is day 61 (0-based yday = 60, %j = 061)
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local dt = DateTime.New(2024, 3, 1, 0, 0, 0, 0, 0)
                return tostring(dt:Format('%j') == '061')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Decimal_Parse_ScientificLargePositiveExp_IsExact()
        {
            // 1.5E+3 = 1500; verifies exponent arithmetic stays in int, not int16_t
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local d = Decimal.FromString('1.5E+3')
                return tostring(tostring(d) == '1500')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Decimal_Format_ZeroWithLargeScale_DoesNotCrash()
        {
            // Zero with scale=10 must format correctly without buffer overflow
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local d = Decimal.FromString('0.0000000000')
                return tostring(d) .. ':' .. d:Scale()
            ");
            r.String.ShouldBe("0.0000000000:10");
        }

        [Fact]
        public async Task DateTime_Parse_Feb30_ReturnsNil()
        {
            // Feb 30 is not a valid date; parse must reject it
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local dt = DateTime.Parse('2024-02-30T00:00:00Z')
                return tostring(dt == nil)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task DateTime_ToOffset_OutOfRange_Errors()
        {
            // An offset outside +-840 minutes must raise a Lua error
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local ok, err = pcall(function()
                    return DateTime.UtcNow():ToOffset(9999)
                end)
                return tostring(ok) .. '|' .. tostring(err ~= nil)
            ");
            r.String.ShouldBe("false|true");
        }

        [Fact]
        public async Task DateTime_New_OutOfRangeOffset_Errors()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local ok, err = pcall(function() return DateTime.New(2024, 1, 1, 0, 0, 0, 0, 9999) end)
                return tostring(ok) .. '|' .. tostring(err ~= nil)
            ");
            r.String.ShouldBe("false|true");
        }

        [Fact]
        public async Task DateTime_FromUnixSeconds_OutOfRangeOffset_Errors()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local ok, err = pcall(function() return DateTime.FromUnixSeconds(0, 9999) end)
                return tostring(ok) .. '|' .. tostring(err ~= nil)
            ");
            r.String.ShouldBe("false|true");
        }

        [Fact]
        public async Task DateTime_FromUnixMilliseconds_OutOfRangeOffset_Errors()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local ok, err = pcall(function() return DateTime.FromUnixMilliseconds(0, 9999) end)
                return tostring(ok) .. '|' .. tostring(err ~= nil)
            ");
            r.String.ShouldBe("false|true");
        }

        [Fact]
        public async Task DateTime_Parse_OutOfRangeFallbackOffset_Errors()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local ok, err = pcall(function() return DateTime.Parse('2024-01-01T00:00:00', 9999) end)
                return tostring(ok) .. '|' .. tostring(err ~= nil)
            ");
            r.String.ShouldBe("false|true");
        }

        [Fact]
        public async Task DateTime_New_ValidMaxOffset_Succeeds()
        {
            // +14:00 (840 minutes) is the maximum legal UTC offset
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local dt = DateTime.New(2024, 1, 1, 0, 0, 0, 0, 840)
                return tostring(dt ~= nil) .. '|' .. tostring(dt and dt:OffsetMinutes())
            ");
            r.String.ShouldBe("true|840");
        }

        // CRC32
        [Fact]
        public async Task CRC32_IsDeterministic()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return tostring(CRC32('hello') == CRC32('hello'))");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task CRC32_DifferentInputs_ProduceDifferentValues()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return tostring(CRC32('hello') ~= CRC32('world'))");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task CRC32_IncrementalMatchesFull()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local full = CRC32('hello world')
                local inc  = CRC32('world', CRC32('hello '))
                return tostring(full == inc)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task StringEqual_TolowerDoesNotMistreatHighBytes()
        {
            // Characters > 127 must not cause UB through the signed-char tolower path.
            // Comparison is case-insensitive for ASCII only: the high bytes must match exactly.
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local same = string.equal('caf\xc3\xa9', 'CAF\xc3\xa9')
                local differentHighByte = string.equal('caf\xc3\xa9', 'caf\xc3\x89')
                return tostring(same) .. ':' .. tostring(differentHighByte)
            ");
            r.String.ShouldBe("true:false");
        }

        [Fact]
        public async Task CSV_SniffDelimiter_FiveFullLines_DoesNotCrash()
        {
            // Five complete lines with semicolons exercises the nLines==maxLines boundary
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local data = 'a;b;c\nd;e;f\ng;h;i\nj;k;l\nm;n;o\n'
                local result = CSV.New(';'):Decode(data)
                local rows = {}
                for _, row in ipairs(result.Rows) do rows[#rows + 1] = table.concat(row, ',') end
                return table.concat(rows, '|')
            ");
            r.String.ShouldBe("a,b,c|d,e,f|g,h,i|j,k,l|m,n,o");
        }

        // CRC64
        [Fact]
        public async Task CRC64_ReturnsNumber()
        {
            using KitsuneEngine engine = new();

            // CRC-64/GO-ISO check value for "123456789"
            LuaValue r = await engine.ExecuteStringAsync("return type(CRC64('hello')) .. ':' .. string.format('%x', CRC64('123456789'))");
            r.String.ShouldBe("number:b90956c775a41001");
        }

        [Fact]
        public async Task CRC64_IsDeterministic()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return tostring(CRC64('test') == CRC64('test'))");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task CRC64_DifferentInputs_ProduceDifferentValues()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return tostring(CRC64('hello') ~= CRC64('world'))");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task CRC64_WithStream_RaisesError()
        {
            // CRC64 rejects stream input with an error rather than silently computing the CRC of
            // empty input.
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New()
                s:Write('hello')
                local ok, err = pcall(CRC64, s)
                return tostring(ok) .. '|' .. tostring(err ~= nil)
            ");
            r.String.ShouldBe("false|true");
        }

        // Time
        [Fact]
        public async Task Time_ReturnsPositiveInteger()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("local t = Time(); return 't>0=' .. tostring(t > 0) .. '|' .. math.type(t)");
            r.String.ShouldBe("t>0=true|integer");
        }

        [Fact]
        public async Task Time_SecondCall_IsGreaterOrEqual()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("local a = Time(); local b = Time(); return tostring(b >= a)");
            r.String.ShouldBe("true");
        }

        // Runtime
        [Fact]
        public async Task Runtime_ReturnsNonNegativeNumber()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return tostring(Runtime() >= 0)");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Runtime_IncreasesAfterSleep()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("local a = Runtime(); Sleep(20); return tostring(Runtime() > a)");
            r.String.ShouldBe("true");
        }

        // GetMemory
        [Fact]
        public async Task GetMemory_ReturnsPositiveValue()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return tostring(GetMemory() > 0)");
            r.String.ShouldBe("true");
        }

        // GlobalMemoryStatus
        [Fact]
        public async Task GlobalMemoryStatus_Default_ReturnsPercentageInRange()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("local p = GlobalMemoryStatus(); return type(p) .. '|p>=0=' .. tostring(p >= 0) .. '|p<=100=' .. tostring(p <= 100)");
            r.String.ShouldBe("number|p>=0=true|p<=100=true");
        }

        [Fact]
        public async Task GlobalMemoryStatus_TotalPhysical_ReturnsPositive()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return tostring(GlobalMemoryStatus(1) > 0)");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task GlobalMemoryStatus_AllTypes_ReturnNumbers()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                for i = 0, 6 do
                    if type(GlobalMemoryStatus(i)) ~= 'number' then return 'false' end
                end
                return 'true'
            ");
            r.String.ShouldBe("true");
        }

        // string.equal
        [Fact]
        public async Task StringEqual_SameString_ReturnsTrue()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return tostring(string.equal('hello', 'hello'))");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task StringEqual_DifferentCase_ReturnsTrue()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return tostring(string.equal('Hello World', 'hello world'))");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task StringEqual_DifferentStrings_ReturnsFalse()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return tostring(string.equal('hello', 'world'))");
            r.String.ShouldBe("false");
        }

        // setenv / getenv
        [Fact]
        public async Task SetEnv_GetEnv_RoundTrip()
        {
            using KitsuneEngine engine = new();

            LuaValue r = await engine.ExecuteStringAsync(@"
                setenv('KITSUNE_UTIL_TEST_1', 'hello_kitsune', true)
                return getenv('KITSUNE_UTIL_TEST_1')
            ");
            r.String.ShouldBe("hello_kitsune");
        }

        [Fact]
        public async Task SetEnv_GetEnv_NonAscii_RoundTripsAndReachesProcessEnvironment()
        {
            using KitsuneEngine engine = new();

            // "Jörg 日本" must survive both directions and land in the real (UTF-16) process
            // environment, which is what child processes and .NET see.
            LuaValue r = await engine.ExecuteStringAsync(@"
                setenv('KITSUNE_UTIL_TEST_UTF8', 'J\xc3\xb6rg \xe6\x97\xa5\xe6\x9c\xac', true)
                return tostring(getenv('KITSUNE_UTIL_TEST_UTF8') == 'J\xc3\xb6rg \xe6\x97\xa5\xe6\x9c\xac')
            ");
            r.String.ShouldBe("true");
            if (OperatingSystem.IsWindows())
            {
                // .NET on Linux keeps its own environment snapshot, so only Windows can check this.
                Environment.GetEnvironmentVariable("KITSUNE_UTIL_TEST_UTF8").ShouldBe("Jörg 日本");
            }
        }

        [Fact]
        public async Task SetEnv_WithoutOverride_PreservesOriginalValue()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                setenv('KITSUNE_UTIL_TEST_2', 'original', true)
                setenv('KITSUNE_UTIL_TEST_2', 'overwritten', false)
                return getenv('KITSUNE_UTIL_TEST_2')
            ");
            r.String.ShouldBe("original");
        }

        [Fact]
        public async Task GetEnv_NonExistentVariable_ReturnsNil()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                return tostring(getenv('KITSUNE_UTIL_TEST_DEFINITELY_NOT_SET_XYZ_9987'))
            ");
            r.String.ShouldBe("nil");
        }

        // table.first
        [Fact]
        public async Task TableFirst_UniqueMatch_ReturnsKey()
        {
            using KitsuneEngine engine = new();

            // Only b maps to 2, so deterministic regardless of iteration order.
            LuaValue r = await engine.ExecuteStringAsync("return table.first({a=1, b=2, c=3}, function(k,v) if v==2 then return k end end)");
            r.String.ShouldBe("b");
        }

        [Fact]
        public async Task TableFirst_UniqueMatch_ReturnsValue()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return tostring(table.first({a=5,b=99,c=5}, function(k,v) if v>50 then return v end end))");
            r.String.ShouldBe("99");
        }

        [Fact]
        public async Task TableFirst_NoMatch_ReturnsNil()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return tostring(table.first({a=1,b=2}, function(k,v) if v>100 then return v end end))");
            r.String.ShouldBe("nil");
        }

        // table.select
        [Fact]
        public async Task TableSelect_FilterEvenNumbers_ReturnsCorrectValues()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local e = table.select({1,2,3,4,5,6}, function(k,v) if v%2==0 then return v end end)
                table.sort(e)
                return #e .. ':' .. table.concat(e, ',')
            ");
            r.String.ShouldBe("3:2,4,6");
        }

        [Fact]
        public async Task TableSelect_NoMatches_ReturnsEmptyTable()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("local t = table.select({1,3,5}, function(k,v) if v%2==0 then return v end end); return type(t) .. '|' .. #t");
            r.String.ShouldBe("table|0");
        }

        // GetIsAdmin
        [Fact]
        public async Task GetIsAdmin_ReturnsBool()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return type(GetIsAdmin())");
            r.String.ShouldBe("boolean");
        }

        // GetComputerName
        [Fact]
        public async Task GetComputerName_ReturnsNonEmptyString()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("local n = GetComputerName(); return type(n) .. '|len>0=' .. tostring(n ~= nil and #n > 0)");
            r.String.ShouldBe("string|len>0=true");
        }

        // BencodeDecode
        [Fact]
        public async Task BencodeDecode_StringField_Decoded()
        {
            using KitsuneEngine engine = new();

            // BencodeDecode wraps each top-level decoded value in an outer array:
            // BencodeDecode(data) returns {[1]=value, [2]=value2, ...}.
            // A bencode dict is therefore at t[1], not t directly.
            LuaValue r = await engine.ExecuteStringAsync("local t = BencodeDecode('d3:foo3:bare'); return type(t) .. '|' .. tostring(t[1].foo)");
            r.String.ShouldBe("table|bar");
        }

        [Fact]
        public async Task BencodeDecode_IntegerField_Decoded()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("local t = BencodeDecode('d3:numi42ee'); return type(t) .. '|' .. tostring(t[1].num)");
            r.String.ShouldBe("table|42");
        }

        [Fact]
        public async Task BencodeDecode_ListField_Decoded()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("local t = BencodeDecode('d4:listli1ei2ei3eee'); return type(t[1].list) .. '|' .. #t[1].list");
            r.String.ShouldBe("table|3");
        }

        [Fact]
        public async Task BencodeDecode_NestedDict_Decoded()
        {
            using KitsuneEngine engine = new();

            // 'd5:outerd5:inneri99eee' encodes {outer={inner=99}}
            LuaValue r = await engine.ExecuteStringAsync("local t = BencodeDecode('d5:outerd5:inneri99eee'); return type(t[1].outer) .. '|' .. tostring(t[1].outer.inner)");
            r.String.ShouldBe("table|99");
        }

        // GetLastError
        [Fact]
        public async Task GetLastError_WithCode2_ReturnsNonEmptyMessageAndCode()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("local m,c = GetLastError(2); return type(m) .. '|len>0=' .. tostring(#m > 0) .. '|' .. type(c)");
            r.String.ShouldBe("string|len>0=true|number");
        }

        [Fact]
        public async Task GetLastError_Message_IsValidUtf8WithoutTrailingNewline()
        {
            using KitsuneEngine engine = new();

            // Localized system messages must come back as UTF-8, trimmed.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m = GetLastError(5)
                return 'validUtf8=' .. tostring(utf8.len(m) ~= nil) .. '|noTrailingNewline=' .. tostring(m:find('[\r\n]$') == nil)
            ");
            r.String.ShouldBe("validUtf8=true|noTrailingNewline=true");
        }

        [Fact]
        public async Task GetLastError_NoArgs_ReturnsString()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return type((GetLastError()))");
            r.String.ShouldBe("string");
        }

        // c global variable
        [Fact]
        public async Task CGlobal_IsTable()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return type(c)");
            r.String.ShouldBe("table");
        }

        [Fact]
        public async Task CGlobal_LF_MatchesNewline()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return tostring(c.LF == '\\n')");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task CGlobal_HasAtLeast32Entries()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("local n=0; for _ in pairs(c) do n=n+1 end; return tostring(n>=32)");
            r.String.ShouldBe("true");
        }

        // Global variables
        [Fact]
        public async Task VERSION_Global_IsNonEmptyString()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return type(VERSION) .. '|len>0=' .. tostring(#VERSION > 0)");
            r.String.ShouldBe("string|len>0=true");
        }

        [Fact]
        public async Task CPUID_Global_IsNonEmptyString()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return type(CPUID) .. '|len>0=' .. tostring(#CPUID > 0)");
            r.String.ShouldBe("string|len>0=true");
        }

        [Fact]
        public async Task DEBUG_Global_IsBoolOrNil()
        {
            using KitsuneEngine engine = new();

            // DEBUG is true in debug builds; the global is not defined in release builds.
            LuaValue r = await engine.ExecuteStringAsync("return tostring(DEBUG)");
#if DEBUG
            r.String.ShouldBe("true");
#else
            r.String.ShouldBe("nil");
#endif
        }

        // Dns
        [Fact]
        public async Task Dns_Localhost_ReturnsString()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("local ip = Dns('localhost'); return tostring(ip ~= nil) .. '|' .. type(ip)");
            r.String.ShouldBe("true|string");
        }

        [Fact]
        public async Task Dns_WithFullFlag_ReturnsTable()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return tostring(type(Dns('localhost', true))=='table')");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Dns_WithFullFlag_EntryHasTypeAndIPFields()
        {
            using KitsuneEngine engine = new();

            // Each entry must have a string 'Type' ("IPV4" or "IPV6") and a string 'IP'.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local results = Dns('localhost', true)
                if type(results) ~= 'table' or #results == 0 then return 'no entries for localhost' end
                local entry = results[1]
                return type(entry.Type) .. '|' .. type(entry.IP) .. '|typeIsIpv4Or6='
                    .. tostring(entry.Type == 'IPV4' or entry.Type == 'IPV6')
            ");
            r.String.ShouldBe("string|string|typeIsIpv4Or6=true");
        }

        // Base64
        [Fact]
        public async Task Base64_Encode_ReturnsCorrectString()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return Base64.Encode('hello')");
            r.String.ShouldBe("aGVsbG8=");
        }

        [Fact]
        public async Task Base64_Decode_RoundTrip()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return Base64.Decode(Base64.Encode('kitsune engine'))");
            r.String.ShouldBe("kitsune engine");
        }

        [Fact]
        public async Task Base64_BinaryRoundTrip_PreservesBytes()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("local b = '\\0\\1\\2\\255'; return tostring(Base64.Decode(Base64.Encode(b)) == b)");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Base64_GetEncodeTable_Returns64CharString()
        {
            using KitsuneEngine engine = new();

            // The default RFC 4648 alphabet is exactly 64 characters starting with 'ABCD'.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = Base64.GetEncodeTable()
                return type(t) .. '|' .. #t .. '|' .. t:sub(1, 4)
            ");
            r.String.ShouldBe("string|64|ABCD");
        }

        [Fact]
        public async Task Base64_SetEncodeTable_CustomTable_ChangesEncoding()
        {
            using KitsuneEngine engine = new();

            // Swap to URL-safe alphabet and verify the encoding changes accordingly.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local default = 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/'
                local urlsafe = 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_'
                local input   = string.char(251)   -- 0xFB: top-6-bits = 62
                local std_enc = Base64.Encode(input)
                Base64.SetEncodeTable(urlsafe)
                local url_enc = Base64.Encode(input)
                Base64.SetEncodeTable(default)      -- restore default
                return tostring(std_enc ~= url_enc) .. '|' .. url_enc:sub(1,1)
            ");
            r.String.ShouldBe("true|-");
        }

        [Fact]
        public async Task Base64_SetEncodeTable_RestoreDefault_RoundTripsCorrectly()
        {
            using KitsuneEngine engine = new();

            // After restoring the default table, standard round-trips must still work.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local default = 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/'
                Base64.SetEncodeTable(default)
                local plain = 'hello world'
                return tostring(Base64.Decode(Base64.Encode(plain)) == plain)
            ");
            r.String.ShouldBe("true");
        }

        // Hashing
        [Fact]
        public async Task SHA256_OfAbc_MatchesEngineOutput()
        {
            using KitsuneEngine engine = new();

            // RFC 6234 test vector for SHA-256 of "abc".
            LuaValue r = await engine.ExecuteStringAsync(@"
                local h = SHA256.New()
                h:Update('abc')
                return h:Finish()
            ");
            r.String.ShouldBe("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad");
        }

        [Fact]
        public async Task SHA256_IncrementalUpdateMatchesSingle()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local h1 = SHA256.New(); h1:Update('hello world'); local hex1 = h1:Finish()
                local h2 = SHA256.New(); h2:Update('hello'); h2:Update(' world'); local hex2 = h2:Finish()
                return tostring(hex1 == hex2)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task MD5_KnownVector_ReturnsCorrectHex()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local h = MD5.New(); h:Update('abc'); return h:Finish()
            ");
            r.String.ShouldBe("900150983cd24fb0d6963f7d28e17f72");
        }

        [Fact]
        public async Task MD5_EmptyInput_ReturnsKnownHash()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("local h = MD5.New(); h:Update(''); return h:Finish()");
            r.String.ShouldBe("d41d8cd98f00b204e9800998ecf8427e");
        }

        [Fact]
        public async Task SHA1_KnownVector_ReturnsCorrectHex()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("local h = SHA1.New(); h:Update('abc'); return h:Finish()");
            r.String.ShouldBe("a9993e364706816aba3e25717850c26c9cd0d89d");
        }

        [Fact]
        public async Task SHA256_Finish_ReturnsBinaryWith32Bytes()
        {
            using KitsuneEngine engine = new();

            // Finish() returns two values: the hex string and a raw 32-byte binary digest.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local h = SHA256.New()
                h:Update('abc')
                local hex, bin = h:Finish()
                return type(bin) .. '|' .. #bin
            ");
            r.String.ShouldBe("string|32");
        }

        [Fact]
        public async Task SHA256_BinaryMatchesHex()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local h = SHA256.New()
                h:Update('abc')
                local hex, bin = h:Finish()
                local rebuilt = ''
                for i = 1, 32 do rebuilt = rebuilt .. string.format('%02x', string.byte(bin, i)) end
                return tostring(hex == rebuilt)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task MD5_Finish_ReturnsBinaryWith16Bytes()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local h = MD5.New()
                h:Update('abc')
                local hex, bin = h:Finish()
                return type(bin) .. '|' .. #bin
            ");
            r.String.ShouldBe("string|16");
        }

        [Fact]
        public async Task SHA1_Finish_ReturnsBinaryWith20Bytes()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local h = SHA1.New()
                h:Update('abc')
                local hex, bin = h:Finish()
                return type(bin) .. '|' .. #bin
            ");
            r.String.ShouldBe("string|20");
        }

        // Json
        // All operations require an instance (Json.New() or Json.New()).
        // Json.Null is the sentinel value for JSON null.

        // Instance round-trips
        [Fact]
        public async Task Json_Encode_ProducesValidJson()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local j = Json.New()
                local t = j:Decode(j:Encode({x=1, y='hello', z=true}))
                return tostring(t.x) .. '|' .. tostring(t.y) .. '|' .. tostring(t.z)
            ");
            r.String.ShouldBe("1|hello|true");
        }

        [Fact]
        public async Task Json_DecodeArray_PreservesOrder()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local j = Json.New()
                local t = j:Decode('[10,20,30]')
                return tostring(t[1]) .. '|' .. tostring(t[2]) .. '|' .. tostring(t[3])
            ");
            r.String.ShouldBe("10|20|30");
        }

        [Fact]
        public async Task Json_NestedTable_EncodesAndDecodes()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local j = Json.New()
                local orig = {a={b={c=42}}}
                local t = j:Decode(j:Encode(orig))
                return tostring(t.a.b.c == 42)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Json_AllBasicTypes_RoundTrip()
        {
            using KitsuneEngine engine = new();

            // Verifies every basic Lua type survives an encode/decode cycle.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local j = Json.New()
                local orig = {
                    s   = 'hello',
                    n   = 42,
                    f   = 3.14,
                    bt  = true,
                    bf  = false,
                    arr = {1, 2, 3},
                    obj = {nested = 'value'},
                }
                local t = j:Decode(j:Encode(orig))
                return table.concat({tostring(t.s), tostring(t.n), tostring(t.f), tostring(t.bt), tostring(t.bf),
                    #t.arr, tostring(t.arr[2]), tostring(t.obj.nested)}, '|')
            ");
            r.String.ShouldBe("hello|42|3.14|true|false|3|2|value");
        }

        [Fact]
        public async Task Json_InstanceReuse_MultipleCalls()
        {
            using KitsuneEngine engine = new();

            // The same instance must work correctly for multiple encode/decode calls.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local j = Json.New()
                local s1 = j:Encode({a=1})
                local s2 = j:Encode({b=2})
                local t1 = j:Decode(s1)
                local t2 = j:Decode(s2)
                return tostring(t1.a) .. '|' .. tostring(t2.b) .. '|' .. tostring(t1.b) .. '|' .. tostring(t2.a)
            ");
            r.String.ShouldBe("1|2|nil|nil");
        }

        // Number encoding
        [Fact]
        public async Task Json_Integer_EncodedWithoutDecimal()
        {
            using KitsuneEngine engine = new();

            // Integers must round-trip as integers (no ".0" suffix).
            LuaValue r = await engine.ExecuteStringAsync(@"
                local j = Json.New()
                local s = j:Encode(42)
                local v = j:Decode(s)
                return s .. '|' .. math.type(v)
            ");
            r.String.ShouldBe("42|integer");
        }

        [Fact]
        public async Task Json_Float_Preserved_OnRoundTrip()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local j = Json.New()
                local v = j:Decode(j:Encode(3.14))
                return math.type(v) .. '|' .. tostring(v)
            ");
            r.String.ShouldBe("float|3.14");
        }

        [Fact]
        public async Task Json_NaN_EncodesAsNull()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return Json.New():Encode(0/0)");
            r.String.ShouldBe("null");
        }

        [Fact]
        public async Task Json_Function_EncodesAsNull()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return Json.New():Encode(function() end)");
            r.String.ShouldBe("null");
        }

        [Fact]
        public async Task Json_Thread_EncodesAsNull()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return Json.New():Encode(coroutine.create(function() end))");
            r.String.ShouldBe("null");
        }

        [Fact]
        public async Task Json_Userdata_EncodesAsNull()
        {
            using KitsuneEngine engine = new();

            // A Stream is a full userdata; it is not JSON-serializable.
            LuaValue r = await engine.ExecuteStringAsync("return Json.New():Encode(Stream.New())");
            r.String.ShouldBe("null");
        }

        [Fact]
        public async Task Json_UnserializableInArray_EncodesAsNull()
        {
            using KitsuneEngine engine = new();

            // Functions embedded in arrays produce a valid array with null slots.
            LuaValue r = await engine.ExecuteStringAsync(@"
                return Json.New(false):Encode({ 1, function() end, 3 })
            ");
            r.String.ShouldBe("[1,null,3]");
        }

        [Fact]
        public async Task Json_UnserializableInObject_EncodesAsNull()
        {
            using KitsuneEngine engine = new();

            // Functions as object values produce valid JSON with null values.
            LuaValue r = await engine.ExecuteStringAsync(@"
                return Json.New(false):Encode({ x = function() end })
            ");
            r.String.ShouldBe("{\"x\":null}");
        }

        [Fact]
        public async Task Json_PositiveInfinity_EncodesAsSpecialLiteral()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return Json.New():Encode(math.huge)");
            r.String.ShouldBe("1e+9999");
        }

        // Boolean / nil encoding
        [Fact]
        public async Task Json_Boolean_True_EncodesCorrectly()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return Json.New():Encode(true)");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Json_Boolean_False_EncodesCorrectly()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return Json.New():Encode(false)");
            r.String.ShouldBe("false");
        }

        [Fact]
        public async Task Json_Nil_EncodesAsNull()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return Json.New():Encode(nil)");
            r.String.ShouldBe("null");
        }

        // Array vs object detection
        [Fact]
        public async Task Json_SequenceTable_EncodesAsArray()
        {
            using KitsuneEngine engine = new();

            // A table with consecutive integer keys 1..n encodes as a JSON array.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local j = Json.New(false)
                local s = j:Encode({10, 20, 30})
                local t = j:Decode(s)
                return s .. '|' .. tostring(t[1]) .. '|' .. tostring(t[2]) .. '|' .. tostring(t[3])
            ");
            r.String.ShouldBe("[10,20,30]|10|20|30");
        }

        [Fact]
        public async Task Json_EmptyTable_EncodesAsArray()
        {
            using KitsuneEngine engine = new();

            // A table with only string keys encodes as a JSON object; a truly empty table encodes as [].
            LuaValue r = await engine.ExecuteStringAsync("return Json.New():Encode({})");
            r.String.ShouldBe("[]");
        }

        [Fact]
        public async Task Json_StringKeyTable_EncodesAsObject()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local j = Json.New()
                local t = j:Decode(j:Encode({hello='world'}))
                return t.hello
            ");
            r.String.ShouldBe("world");
        }

        [Fact]
        public async Task Json_New_WithTrue_ProducesPrettyOutput()
        {
            using KitsuneEngine engine = new();

            // Json.New(true) must create a pretty-printing instance.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local j = Json.New(true)
                return tostring(j:Encode({a=1}):find('\n') ~= nil)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Json_New_WithFalse_ProducesCompactOutput()
        {
            using KitsuneEngine engine = new();

            // Json.New(false) must create a compact instance.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local j = Json.New(false)
                return tostring(j:Encode({a=1}):find('\n') == nil)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Json_New_NoArg_ProducesIndentedOutput()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local j = Json.New()
                return tostring(j:Encode({a=1}):find('\n') ~= nil)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Json_New_False_ProducesCompactOutput()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                return Json.New(false):Encode({a=1})
            ");
            r.String.ShouldBe("{\"a\":1}");
        }

        [Fact]
        public async Task Json_New_CalledOnInstance_UsesTheDefault()
        {
            using KitsuneEngine engine = new();

            // New() called on an instance gets that instance as its first argument; only a
            // boolean selects the format, so this is the default (indented) instance.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local j2 = Json.New(false):New()
                return tostring(j2:Encode({a=1}):find('\n') ~= nil)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Json_MixedTable_EncodesAsObject_IntegerKeysBecomesStrings()
        {
            using KitsuneEngine engine = new();

            // Mixed tables (integer and string keys) encode as JSON objects;
            // integer keys become string keys on the round-trip.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local j   = Json.New()
                local t   = {[1]='a', b=2}
                local s   = j:Encode(t)
                local dec = j:Decode(s)
                return tostring(dec['1']) .. '|' .. tostring(dec.b) .. '|' .. tostring(dec[1])
            ");
            r.String.ShouldBe("a|2|nil");
        }

        // String escaping
        [Fact]
        public async Task Json_DecodeEscapes_HandledCorrectly()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local j = Json.New()
                local s = j:Encode('line1\nline2\ttab""quote""')
                local v = j:Decode(s)
                return tostring(v == 'line1\nline2\ttab""quote""')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Json_DecodeUnicodeEscapes_SurrogatePairAndUnpaired()
        {
            using KitsuneEngine engine = new();

            // A valid pair decodes to one character; unpaired surrogates become U+FFFD and
            // never produce invalid UTF-8; a character after an unpaired high surrogate is kept.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local j = Json.New()
                local pair     = j:Decode([[""😀""]])
                local loneHigh = j:Decode([[""\uD83Dx""]])
                local loneLow  = j:Decode([[""a\uDC00b""]])
                local highThen = j:Decode([[""\uD83DA""]])
                local function hex(s) return (s:gsub('.', function(c) return string.format('%02x', c:byte()) end)) end
                return hex(pair) .. '|' .. hex(loneHigh) .. '|' .. hex(loneLow) .. '|' .. hex(highThen)
                    .. '|validUtf8=' .. tostring(utf8.len(pair .. loneHigh .. loneLow .. highThen) ~= nil)
            ");
            r.String.ShouldBe("f09f9880|efbfbd78|61efbfbd62|efbfbd41|validUtf8=true");
        }

        [Fact]
        public async Task Json_DecodeUnicodeEscapes_UnpairedHighSurrogateBeforeValidPair()
        {
            using KitsuneEngine engine = new();

            // An unpaired high surrogate followed by another high surrogate must not swallow it:
            // the second one still pairs with the low surrogate after it.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local j = Json.New()
                local strayThenPair = j:Decode([[""\uD800😀""]])
                local twoHighs      = j:Decode([[""\uD800\uD801x""]])
                local threeHighs    = j:Decode([[""\uD800\uD801😀""]])
                local function hex(s) return (s:gsub('.', function(c) return string.format('%02x', c:byte()) end)) end
                return hex(strayThenPair) .. '|' .. hex(twoHighs) .. '|' .. hex(threeHighs)
            ");
            r.String.ShouldBe("efbfbdf09f9880|efbfbdefbfbd78|efbfbdefbfbdf09f9880");
        }

        [Fact]
        public async Task Json_Encode_InvalidUtf8_BecomesReplacementChar()
        {
            using KitsuneEngine engine = new();

            // Valid multi-byte UTF-8 passes through; a stray byte (ANSI 'é' = 0xE9) becomes
            // U+FFFD so the output is always valid JSON, in values and keys alike.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local j = Json.New(false)
                local out = j:Encode({ ['k\xe9'] = 'caf\xe9 \xc3\xa9 \xf0\x9f\x98\x80' })
                return out .. '|validUtf8=' .. tostring(utf8.len(out) ~= nil)
            ");
            r.String.ShouldBe("{\"k�\":\"caf� é 😀\"}|validUtf8=true");
        }

        [Fact]
        public async Task Json_Decode_BomSkipped_ForFunctionAndStreamSources()
        {
            using KitsuneEngine engine = new();

            // A UTF-8 BOM (as written by many Windows editors) is skipped for every source type.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local j = Json.New()
                local text = '\xef\xbb\xbf{""a"":1}'
                local done = false
                local fromFn = j:Decode(function()
                    if done then return nil end
                    done = true
                    return text
                end)
                local fromStream = j:Decode(Stream.New(text))
                local fromString = j:Decode(text)
                return tostring(fromFn.a) .. '|' .. tostring(fromStream.a) .. '|' .. tostring(fromString.a)
            ");
            r.String.ShouldBe("1|1|1");
        }

        [Fact]
        public async Task Json_Decode_NumberTooLong_RaisesError()
        {
            using KitsuneEngine engine = new();

            // A number literal that exceeds the internal buffer size must raise an error
            // rather than silently producing a wrong value.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local ok, err = pcall(function()
                    return Json.New():Decode('1234567890123456789012345678901234567890123456789012345678901234')
                end)
                return tostring(ok) .. '|' .. type(err)
            ");
            r.String.ShouldBe("false|string");
        }

        [Fact]
        public async Task Json_Decode_63DigitNumber_ParsesWithoutError()
        {
            using KitsuneEngine engine = new();

            // A number literal just within the internal limit must parse without error.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local ok, v = pcall(function()
                    return Json.New():Decode('123456789012345678901234567890123456789012345678901234567890123')
                end)
                return tostring(ok) .. '|' .. type(v)
            ");
            r.String.ShouldBe("true|number");
        }

        [Fact]
        public async Task Json_UnicodeEscape_DecodedCorrectly()
        {
            using KitsuneEngine engine = new();

            // \u0041 is 'A', \u00E9 is 'é' (U+00E9)
            LuaValue r = await engine.ExecuteStringAsync(@"
                local j  = Json.New()
                local a  = j:Decode('""\\u0041""')
                local e  = j:Decode('""\\u00E9""')
                return a .. '|' .. e
            ");
            r.String.ShouldBe("A|é");
        }

        [Fact]
        public async Task Json_StringWithBackslash_RoundTrips()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local j = Json.New()
                local s = 'path\\to\\file'
                return tostring(j:Decode(j:Encode(s)) == s)
            ");
            r.String.ShouldBe("true");
        }

        // Null sentinel
        [Fact]
        public async Task Json_NullSentinel_RoundTrips()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local j   = Json.New(false)
                j:SetDecodeNull(true)
                local enc = j:Encode({v=Json.Null})
                local dec = j:Decode(enc)
                return tostring(dec.v == Json.Null) .. '|' .. enc
            ");
            r.String.ShouldBe("true|{\"v\":null}");
        }

        [Fact]
        public async Task Json_Null_IsDistinctFromNil()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return tostring(Json.Null ~= nil)");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Json_Null_SameReferenceEveryTime()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return tostring(Json.Null == Json.Null)");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Json_DecodeNull_ReturnsNilByDefault()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return tostring(Json.New():Decode('null') == nil)");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Json_EncodeNull_ProducesNullLiteral()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return Json.New():Encode(Json.Null)");
            r.String.ShouldBe("null");
        }

        // Encode / Decode
        [Fact]
        public async Task Json_Decode_ReturnsTable()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local j = Json.New()
                local t = j:Decode('{""a"":1,""b"":""hello""}')
                return tostring(t.a) .. '|' .. tostring(t.b)
            ");
            r.String.ShouldBe("1|hello");
        }

        [Fact]
        public async Task Json_RecursionDetected_ThrowsError()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local j = Json.New()
                local t = {}
                t.self = t
                local ok, err = pcall(function() j:Encode(t) end)
                return tostring(ok) .. '|' .. tostring(err)
            ");
            r.String.ShouldStartWith("false|");
            r.String.ShouldContain("recursion");
        }

        // Stream I/O
        [Fact]
        public async Task Json_EncodeIntoStream_StreamContainsValidJson()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local j = Json.New()
                local s = Stream.New()
                j:EncodeIntoStream(s, {a=1, b=2})
                s:Seek(0)
                local t = j:Decode(s:Read())
                return tostring(t.a) .. '|' .. tostring(t.b)
            ");
            r.String.ShouldBe("1|2");
        }

        [Fact]
        public async Task Json_EncodeIntoStream_ReturnsTrueOnSuccess()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local j  = Json.New()
                local s  = Stream.New()
                local ok = j:EncodeIntoStream(s, 42)
                return tostring(ok == true)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Json_DecodeFromStream_RoundTrip()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local j = Json.New()
                local s = Stream.New()
                j:EncodeIntoStream(s, {x=99, y='hello', z=true})
                s:Seek(0)
                local t = j:DecodeFromStream(s)
                return tostring(t.x) .. '|' .. tostring(t.y) .. '|' .. tostring(t.z)
            ");
            r.String.ShouldBe("99|hello|true");
        }

        [Fact]
        public async Task Json_EncodeIntoStream_PrettyFlag_Respected()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local j = Json.New(true)
                local s = Stream.New()
                j:EncodeIntoStream(s, {a=1})
                s:Seek(0)
                return tostring(s:Read():find('\n') ~= nil)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Json_EncodeIntoStream_NonWritableStream_ReturnsFalse()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local j = Json.New()
                local OPEN, CLOSE, CAP_READ = 0, 1, 1
                local s = Stream.New(function(op)
                    if op == OPEN  then return CAP_READ end
                    if op == CLOSE then return true end
                end)
                local ok, err = j:EncodeIntoStream(s, 'test')
                return tostring(ok) .. '|' .. type(err)
            ");
            r.String.ShouldBe("false|string");
        }

        [Fact]
        public async Task Json_DecodeFromStream_NonReadableStream_ReturnsNilAndError()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local j = Json.New()
                local OPEN, CLOSE, CAP_WRITE = 0, 1, 2
                local s = Stream.New(function(op)
                    if op == OPEN  then return CAP_WRITE end
                    if op == CLOSE then return true end
                end)
                local val, err = j:DecodeFromStream(s)
                return tostring(val) .. '|' .. type(err)
            ");
            r.String.ShouldBe("nil|string");
        }

        [Fact]
        public async Task Json_EncodeDecodeFromStream_LargePayload_AllValuesCorrect()
        {
            using KitsuneEngine engine = new();

            // 1000 integers produce ~3900 bytes, exercising multiple streaming flushes
            // during encode and multi-chunk reads during decode.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local j    = Json.New()
                local data = {}
                for i = 1, 1000 do data[i] = i end
                local s = Stream.New()
                j:EncodeIntoStream(s, data)
                s:Seek(0)
                local t = j:DecodeFromStream(s)
                return #t .. '|' .. tostring(t[1]) .. '|' .. tostring(t[500]) .. '|' .. tostring(t[1000])
            ");
            r.String.ShouldBe("1000|1|500|1000");
        }

        [Fact]
        public async Task Json_EncodeIntoStream_NullSentinel_RoundTrips()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local j = Json.New()
                j:SetDecodeNull(true)
                local s = Stream.New()
                j:EncodeIntoStream(s, {v = Json.Null})
                s:Seek(0)
                local t = j:DecodeFromStream(s)
                return tostring(t.v == Json.Null)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Json_DecodeFromStream_ReadsFromCurrentPosition()
        {
            using KitsuneEngine engine = new();

            // Encode two values back-to-back; seek to the boundary and verify
            // DecodeFromStream picks up only the second value.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local j = Json.New()
                local s = Stream.New()
                j:EncodeIntoStream(s, 'first')
                local split = s:pos()
                j:EncodeIntoStream(s, 'second')
                s:Seek(split)
                local v = j:DecodeFromStream(s)
                return tostring(v == 'second')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Json_EncodeIntoStream_AdvancesStreamPosition()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local j = Json.New()
                local s = Stream.New()
                j:EncodeIntoStream(s, 42)
                return tostring(s:pos() == 2)   -- '42' is 2 bytes
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Json_DecodeFromStream_PackedObjects_DecodesSequentially()
        {
            using KitsuneEngine engine = new();

            // Three JSON objects written end-to-end with no separator; each
            // DecodeFromStream call must return exactly one object and leave
            // the stream positioned at the start of the next one.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local j = Json.New()
                local s = Stream.New()
                j:EncodeIntoStream(s, {n=1})
                j:EncodeIntoStream(s, {n=2})
                j:EncodeIntoStream(s, {n=3})
                s:Seek(0)
                local a = j:DecodeFromStream(s)
                local b = j:DecodeFromStream(s)
                local c = j:DecodeFromStream(s)
                return tostring(a.n) .. '|' .. tostring(b.n) .. '|' .. tostring(c.n)
            ");
            r.String.ShouldBe("1|2|3");
        }

        [Fact]
        public async Task Json_DecodeFromStream_PackedWithWhitespace_DecodesSequentially()
        {
            using KitsuneEngine engine = new();

            // Whitespace and newlines between JSON values must be treated as
            // insignificant separators, matching the behaviour for regular Decode.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local j = Json.New()
                local s = Stream.New()
                s:Write('{""a"":1}' .. '\n\n' .. '{""b"":2}')
                s:Seek(0)
                local t1 = j:DecodeFromStream(s)
                local t2 = j:DecodeFromStream(s)
                return tostring(t1.a) .. '|' .. tostring(t2.b)
            ");
            r.String.ShouldBe("1|2");
        }

        // Encode stream as JSON value
        [Fact]
        public async Task Json_Encode_Stream_ReadableSeekable_ProducesJsonString()
        {
            using KitsuneEngine engine = new();

            // A readable+seekable stream encodes as a JSON string of its full contents,
            // regardless of the current cursor position.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local j = Json.New()
                local s = Stream.New('hello')
                return j:Encode(s)
            ");
            r.String.ShouldBe("\"hello\"");
        }

        [Fact]
        public async Task Json_Encode_Stream_EmptyStream_ProducesNull()
        {
            using KitsuneEngine engine = new();

            // An empty stream has no bytes and encodes as null.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local j = Json.New()
                local s = Stream.New()
                return j:Encode(s)
            ");
            r.String.ShouldBe("null");
        }

        [Fact]
        public async Task Json_Encode_Stream_PreservesReadPosition()
        {
            using KitsuneEngine engine = new();

            // The caller's stream position must be restored after encoding.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local j = Json.New()
                local s = Stream.New('ABCDE')
                s:Seek(3)
                j:Encode(s)
                return tostring(s:pos() == 3)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Json_Encode_Stream_QuoteInContent_EscapedCorrectly()
        {
            using KitsuneEngine engine = new();

            // A double-quote byte inside the stream must be JSON-escaped as \".
            LuaValue r = await engine.ExecuteStringAsync(@"
                local j = Json.New()
                local s = Stream.New('a""b')
                return j:Encode(s)
            ");
            r.String.ShouldBe("\"a\\\"b\"");
        }

        [Fact]
        public async Task Json_Encode_Stream_AsTableValue_RoundTripsAsString()
        {
            using KitsuneEngine engine = new();

            // A stream used as a table value encodes as a JSON string;
            // after decode, the value is a Lua string (JSON has no stream type).
            LuaValue r = await engine.ExecuteStringAsync(@"
                local j = Json.New()
                local s = Stream.New('hi')
                local t = j:Decode(j:Encode({data = s}))
                return t.data
            ");
            r.String.ShouldBe("hi");
        }

        [Fact]
        public async Task Json_EncodeIntoStream_StreamValue_WritesJsonString()
        {
            using KitsuneEngine engine = new();

            // When the VALUE being encoded is itself a stream, EncodeIntoStream must
            // write the stream's contents as a JSON string to the destination stream.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local j   = Json.New()
                local src = Stream.New('world')
                local dst = Stream.New()
                j:EncodeIntoStream(dst, src)
                dst:Seek(0)
                return dst:Read()
            ");
            r.String.ShouldBe("\"world\"");
        }

        [Fact]
        public async Task Json_Encode_UnknownUserdata_ProducesNull()
        {
            using KitsuneEngine engine = new();

            // Any userdata that is not a stream or a known value type must encode as null.
            // Json.New() returns a LuaJson userdata, which is neither.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local j = Json.New()
                return j:Encode(Json.New())
            ");
            r.String.ShouldBe("null");
        }

        // Text
        [Fact]
        public async Task Text_Utf16_RoundTrip_IncludingSurrogatePair()
        {
            using KitsuneEngine engine = new();

            // 'A' (1 unit), 'é' (1 unit), '😀' (surrogate pair) -> 8 bytes of UTF-16LE, and back.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = 'A\xc3\xa9\xf0\x9f\x98\x80'
                local b = Text.ToUtf16(s)
                local hex = b:gsub('.', function(c) return string.format('%02x', c:byte()) end)
                return hex .. '|' .. Text.FromUtf16(b)
            ");
            r.String.ShouldBe("4100e9003dd800de|Aé😀");
        }

        [Fact]
        public async Task Text_Utf16_InvalidInput_BecomesReplacementChar()
        {
            using KitsuneEngine engine = new();

            // A lone high surrogate and a stray UTF-8 continuation byte both become U+FFFD;
            // a trailing odd byte is ignored.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local fromBadUtf16 = Text.FromUtf16('\x3d\xd8' .. 'B\0' .. 'x')
                local toFromBadUtf8 = Text.FromUtf16(Text.ToUtf16('a\x80b'))
                local function hex(s) return (s:gsub('.', function(c) return string.format('%02x', c:byte()) end)) end
                return hex(fromBadUtf16) .. '|' .. hex(toFromBadUtf8)
            ");
            r.String.ShouldBe("efbfbd42|61efbfbd62");
        }

        [Fact]
        public async Task Text_Utf16_Empty_ReturnsEmpty()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                return '[' .. Text.ToUtf16('') .. ']|[' .. Text.FromUtf16('') .. ']'
            ");
            r.String.ShouldBe("[]|[]");
        }

        [Fact]
        public async Task Text_Codepage_1252_RoundTrip()
        {
            using KitsuneEngine engine = new();

            // Windows-1252: 'é' = 0xE9, '€' = 0x80.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local utf8 = 'caf\xc3\xa9 \xe2\x82\xac5'
                local ansi = Text.ToCodepage(utf8, 1252)
                local hex = ansi:gsub('.', function(c) return string.format('%02x', c:byte()) end)
                return hex .. '|' .. Text.FromCodepage(ansi, 1252)
            ");
            r.String.ShouldBe("636166e9208035|café €5");
        }

        [Fact]
        public async Task Text_Codepage_UnmappableChar_BecomesQuestionMark()
        {
            using KitsuneEngine engine = new();

            // '测' has no Windows-1252 representation.
            LuaValue r = await engine.ExecuteStringAsync(@"
                return Text.ToCodepage('a\xe6\xb5\x8bb', 1252)
            ");
            r.String.ShouldBe("a?b");
        }

        [Fact]
        public async Task Text_Codepage_Unsupported_RaisesError()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local ok1 = pcall(Text.FromCodepage, 'abc', 424242)
                local ok2 = pcall(Text.ToCodepage, 'abc', 424242)
                return tostring(ok1) .. '|' .. tostring(ok2)
            ");
            r.String.ShouldBe("false|false");
        }

        [WindowsOnlyFact]
        public async Task Text_Codepage_Zero_IsSystemAnsiCodePage()
        {
            // Code page 0 is the system ANSI code page, not CP_ACP: kitsune.exe's manifest makes
            // CP_ACP UTF-8, which would make legacy text convert differently per host. This test
            // host has no such manifest, so GetACP() here is the system ANSI code page.
            using KitsuneEngine engine = new();
            engine.SetVariable("acp", LuaValue.FromInt64(GetACP()));
            LuaValue r = await engine.ExecuteStringAsync(@"
                local legacy = 'A\xe9\x80\xa4'
                local text = 'caf\xc3\xa9 \xe2\x82\xac'
                return 'fromDefault==fromAcp=' .. tostring(Text.FromCodepage(legacy) == Text.FromCodepage(legacy, acp))
                    .. '|fromZero==fromAcp=' .. tostring(Text.FromCodepage(legacy, 0) == Text.FromCodepage(legacy, acp))
                    .. '|toDefault==toAcp=' .. tostring(Text.ToCodepage(text) == Text.ToCodepage(text, acp))
            ");
            r.String.ShouldBe("fromDefault==fromAcp=true|fromZero==fromAcp=true|toDefault==toAcp=true");
        }

        [Fact]
        public async Task Text_LowerUpper_AreUnicodeAware()
        {
            using KitsuneEngine engine = new();

            // ASCII, Latin-1 (É/é), Greek (Σ/σ), Cyrillic (Ж/ж); digits and emoji unchanged.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local upper = 'ABC \xc3\x89 \xce\xa3 \xd0\x96 1\xf0\x9f\x98\x80'
                local lower = 'abc \xc3\xa9 \xcf\x83 \xd0\xb6 1\xf0\x9f\x98\x80'
                return Text.Lower(upper) .. '|' .. Text.Upper(lower)
            ");
            r.String.ShouldBe("abc é σ ж 1😀|ABC É Σ Ж 1😀");
        }

        [Fact]
        public async Task Text_Wchar_IsRemoved()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return tostring(Wchar == nil)");
            r.String.ShouldBe("true");
        }

        // Stream UTF-16 read/write
        [Fact]
        public async Task Stream_WriteUtf16_ReadUtf16_RoundTrip()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New()
                local text = 'h\xc3\xa9llo \xf0\x9f\x98\x80'
                local written = s:WriteUtf16(text)
                s:Seek(0)
                local back = s:ReadUtf16()
                -- 6 BMP characters + 1 surrogate pair = 8 units = 16 bytes
                return written .. '|' .. back
            ");
            r.String.ShouldBe("16|héllo 😀");
        }

        [Fact]
        public async Task Stream_ReadUtf16_PartialRead_ReturnsRequestedUnits()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New()
                s:WriteUtf16('abcdef')
                s:Seek(0)
                local first = s:ReadUtf16(2)
                local rest = s:ReadUtf16()
                local after = s:ReadUtf16()
                return first .. '|' .. rest .. '|' .. tostring(after)
            ");
            r.String.ShouldBe("ab|cdef|nil");
        }

        [Fact]
        public async Task Stream_WriteUtf16_MatchesTextToUtf16()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New()
                s:WriteUtf16('x\xc3\xa9')
                s:Seek(0)
                return tostring(s:Read() == Text.ToUtf16('x\xc3\xa9'))
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Timer_InitialState_NotRunning()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("local t = Timer.New(); return tostring(t:IsRunning() == false)");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Timer_AfterStart_IsRunning()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("local t = Timer.New(); t:Start(); return tostring(t:IsRunning())");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Timer_ElapsedAfterSleep_IsPositive()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("local t = Timer.New(); t:Start(); Sleep(20); return tostring(t:Elapsed() > 0)");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Timer_StopAndReset_ElapsedIsZero()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = Timer.New(); t:Start(); Sleep(10); t:Stop(); t:Reset()
                return tostring(t:Elapsed()) .. '|' .. tostring(t:IsRunning())
            ");
            r.String.ShouldBe("0.0|false");
        }

        [Fact]
        public async Task Timer_ElapsedTimeSpan_ReturnsTimeSpanType()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = Timer.New()
                t:Start()
                Sleep(20)
                local ts = t:ElapsedTimeSpan()
                return type(ts) .. '|ms>0=' .. tostring(ts:TotalMilliseconds() > 0)
            ");
            r.String.ShouldBe("userdata|ms>0=true");
        }

        [Fact]
        public async Task Timer_ElapsedTimeSpan_NotStarted_IsZero()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = Timer.New()
                local ts = t:ElapsedTimeSpan()
                return tostring(ts:TotalMilliseconds() == 0)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Timer_ElapsedTimeSpan_MatchesElapsed()
        {
            using KitsuneEngine engine = new();

            // ElapsedTimeSpan and Elapsed should agree to within 1ms
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = Timer.New()
                t:Start()
                Sleep(30)
                t:Stop()
                local ms  = t:Elapsed()
                local ts  = t:ElapsedTimeSpan()
                return tostring(math.abs(ts:TotalMilliseconds() - ms) < 1)
            ");
            r.String.ShouldBe("true");
        }

        // Aes
        [Fact]
        public async Task Aes_EncryptedData_DiffersFromPlaintext()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local key = string.rep('\0', 32)
                local plain = 'secret message!!'
                local enc = Aes.New(key):Encrypt(plain)
                return tostring(enc ~= plain)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Aes_SetIV_RestoredIV_AllowsDecryptWithSameInstance()
        {
            using KitsuneEngine engine = new();

            // Encrypting advances the IV state, so the same instance only decrypts after SetIV restores the original.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local key   = string.rep('\0', 32)
                local iv    = string.rep('\0', 16)
                local plain = 'hello aes world!'
                local ctx   = Aes.New(key, iv)
                local enc   = ctx:Encrypt(plain)
                ctx:SetIV(iv)   -- reset to original IV before decrypting
                local dec   = ctx:Decrypt(enc)
                return tostring(dec == plain)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Aes_DifferentIVs_ProduceDifferentCiphertext()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local key   = string.rep('\0', 32)
                local plain = 'hello different!'
                local enc1  = Aes.New(key, string.rep('\0', 16)):Encrypt(plain)
                local enc2  = Aes.New(key, string.rep('\1', 16)):Encrypt(plain)
                return tostring(enc1 ~= enc2)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Aes_CTRMode_RoundTrip()
        {
            using KitsuneEngine engine = new();

            // CTR (stream cipher): encrypt with one instance, decrypt with a fresh instance
            // sharing the same key and IV. Must produce the original plaintext.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local key   = string.rep('\0', 32)
                local iv    = string.rep('\0', 16)
                local plain = 'hello ctr mode!!'
                local enc   = Aes.New(key, iv, true):Encrypt(plain)
                local dec   = Aes.New(key, iv, true):Decrypt(enc)
                return tostring(dec == plain)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Aes_ECBMode_NoIV_RoundTrip()
        {
            using KitsuneEngine engine = new();

            // ECB mode: created without IV; each block encrypted independently.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local key   = string.rep('\0', 32)
                local plain = 'hello ecb mode!!'   -- exactly 16 bytes (one AES block)
                local enc   = Aes.New(key):Encrypt(plain)
                local dec   = Aes.New(key):Decrypt(enc)
                return tostring(dec == plain)
            ");
            r.String.ShouldBe("true");
        }

        // Stream (in-memory)
        [Fact]
        public async Task Stream_Create_FromString_LoadsDataAtPositionZero()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New('hello stream')
                return s:Read()
            ");
            r.String.ShouldBe("hello stream");
        }

        [Fact]
        public async Task Stream_Create_FromString_PosIsZeroAfterCreate()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New('hello')
                return s:pos() .. '|' .. s:len()
            ");
            r.String.ShouldBe("0|5");
        }

        [Fact]
        public async Task Stream_Create_WithBackendFunction_CallsOpenForCaps()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local OPEN, CLOSE, READ, WRITE = 0, 1, 2, 3
                local STREAM_CAP_READ = 1
                local s = Stream.New(function(op, ...)
                    if op == OPEN then return STREAM_CAP_READ end
                    if op == READ then return 'backend data' end
                    if op == CLOSE then return true end
                end)
                local caps, _ = s:GetInfo()
                return tostring(caps.Caps == STREAM_CAP_READ)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Stream_Create_WithBackendFunction_ReadDelegatesToFunction()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local OPEN, CLOSE, READ = 0, 1, 2
                local STREAM_CAP_READ = 1
                local s = Stream.New(function(op, ...)
                    if op == OPEN then return STREAM_CAP_READ end
                    if op == READ then return 'from backend' end
                    if op == CLOSE then return true end
                end)
                return s:Read()
            ");
            r.String.ShouldBe("from backend");
        }

        [Fact]
        public async Task Stream_CustomBackend_DocExample_WorksCorrectly()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local function makeStream()
                    local OPEN, CLOSE, READ, WRITE = 0, 1, 2, 3
                    local CURPOS, LEN, SETPOS, INFO = 4, 5, 6, 7
                    local CAP_READ, CAP_WRITE, CAP_SEEK = 1, 2, 4
                    local buf = ''
                    local pos = 0
                    return Stream.New(function(op, arg)
                        if op == OPEN then
                            return CAP_READ + CAP_WRITE + CAP_SEEK
                        elseif op == CLOSE then
                            buf = nil
                            return true
                        elseif op == READ then
                            if pos >= #buf then return '' end
                            local n = (arg == 0) and (#buf - pos) or arg
                            local chunk = buf:sub(pos + 1, pos + n)
                            pos = pos + #chunk
                            return chunk
                        elseif op == WRITE then
                            buf = buf:sub(1, pos) .. arg .. buf:sub(pos + #arg + 1)
                            pos = pos + #arg
                            return true
                        elseif op == CURPOS then
                            return pos
                        elseif op == LEN then
                            return #buf
                        elseif op == SETPOS then
                            pos = math.max(0, math.min(arg, #buf))
                            return true
                        elseif op == INFO then
                            return { pos = pos, len = #buf, type = 'lua' }
                        end
                    end)
                end
                local s = makeStream()
                s:Write('hello world')
                s:Seek(6)
                local read = s:Read()
                local p = s:pos()
                local _, info = s:GetInfo()
                return read .. '|' .. p .. '|' .. info.len
            ");
            r.String.ShouldBe("world|11|11");
        }

        [Fact]
        public async Task Stream_WriteAndRead_RoundTrip()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New()
                s:Write('hello stream')
                s:Seek(0)
                return s:Read()
            ");
            r.String.ShouldBe("hello stream");
        }

        [Fact]
        public async Task Stream_PosAndLen_AfterWrite_ReturnCorrectValues()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New()
                s:Write('abcde')
                return s:pos() .. '|' .. s:len()
            ");
            r.String.ShouldBe("5|5");
        }

        [Fact]
        public async Task Stream_GetInfo_ReturnsCapsAndBackendInfo()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New()
                s:Write('hello')
                local caps, info = s:GetInfo()
                return type(caps) .. '|caps>0=' .. tostring(caps.Caps > 0) .. '|' .. type(info) .. '|' .. info.pos
                    .. '|' .. info.len .. '|alloc>=5=' .. tostring(info.alloc >= 5)
            ");
            r.String.ShouldBe("table|caps>0=true|table|5|5|alloc>=5=true");
        }

        [Fact]
        public async Task Stream_Seek_UpdatesPosition()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New()
                s:Write('hello')
                s:Seek(2)
                return tostring(s:pos() == 2)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Stream_WriteByte_ReadByte_RoundTrip()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New()
                s:WriteByte(42)
                s:Seek(0)
                return tostring(s:ReadByte() == 42)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Stream_WriteInt_ReadInt_RoundTrip()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New()
                s:WriteInt(12345)
                s:Seek(0)
                return tostring(s:ReadInt() == 12345)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Stream_Compress_Decompress_RoundTrip()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New()
                s:Write('hello hello hello hello hello')
                local compressed = s:Compress()
                local decompressed = compressed:Decompress()
                return decompressed:Read()
            ");
            r.String.ShouldBe("hello hello hello hello hello");
        }

        [Fact]
        public async Task Stream_Compress_ProducesSmallerOutput()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New()
                s:Write(string.rep('a', 1000))
                s:Seek(0)
                local compressed = s:Compress()
                local _, info = compressed:GetInfo()
                return tostring(info.len < 1000)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Stream_Compress_IntoProvidedStream_RoundTrip()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local src = Stream.New()
                src:Write('hello hello hello hello hello')
                local dst = Stream.New()
                src:Compress(nil, dst)
                local decompressed = dst:Decompress()
                return decompressed:Read()
            ");
            r.String.ShouldBe("hello hello hello hello hello");
        }

        [Fact]
        public async Task Stream_Decompress_IntoProvidedStream_RoundTrip()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local src = Stream.New()
                src:Write('hello hello hello hello hello')
                local compressed = src:Compress()
                local dst = Stream.New()
                compressed:Decompress(nil, dst)
                dst:Seek(0)
                return dst:Read()
            ");
            r.String.ShouldBe("hello hello hello hello hello");
        }

        [Fact]
        public async Task Stream_Compress_AndDecompress_BothIntoProvidedStreams_RoundTrip()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local src = Stream.New()
                src:Write('hello hello hello hello hello')
                local compDst = Stream.New()
                local decompDst = Stream.New()
                src:Compress(nil, compDst)
                compDst:Decompress(nil, decompDst)
                decompDst:Seek(0)
                return decompDst:Read()
            ");
            r.String.ShouldBe("hello hello hello hello hello");
        }

        [Fact]
        public async Task Stream_Compress_ProvidedDst_PositionNotReset()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local src = Stream.New()
                src:Write(string.rep('a', 200))
                local dst = Stream.New()
                src:Compress(nil, dst)
                local _, info = dst:GetInfo()
                return tostring(info.pos > 0)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Stream_Decompress_ProvidedDst_PositionNotReset()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local src = Stream.New()
                src:Write(string.rep('a', 200))
                local compressed = src:Compress()
                local dst = Stream.New()
                compressed:Decompress(nil, dst)
                local _, info = dst:GetInfo()
                return tostring(info.pos > 0)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Stream_WriteFloat_ReadFloat_RoundTrip()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New()
                s:WriteFloat(3.14)
                s:Seek(0)
                local v = s:ReadFloat()
                return tostring(math.abs(v - 3.14) < 0.001)
            ");
            r.String.ShouldBe("true");
        }

        // Stream backend error propagation
        [Fact]
        public async Task Stream_BackendReadError_PropagatesViaPcall()
        {
            using KitsuneEngine engine = new();

            // lua_callk on READ dispatch means a backend error propagates and is caught by pcall.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local OPEN, CLOSE, READ = 0, 1, 2
                local ok, err = pcall(function()
                    local s = Stream.New(function(op)
                        if op == OPEN then return 1 end
                        if op == CLOSE then return true end
                        if op == READ then error('backend read error') end
                    end)
                    s:Read()
                end)
                return tostring(ok) .. '|' .. type(err) .. '|' .. tostring(err)
            ");
            r.String.ShouldStartWith("false|string|");
            r.String.ShouldContain("backend read error");
        }

        [Fact]
        public async Task Stream_BackendWriteError_PropagatesViaPcall()
        {
            using KitsuneEngine engine = new();

            // lua_call_nohook on WRITE dispatch means a backend error bubbles up.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local OPEN, CLOSE, WRITE = 0, 1, 3
                local ok, err = pcall(function()
                    local s = Stream.New(function(op)
                        if op == OPEN then return 2 end
                        if op == CLOSE then return true end
                        if op == WRITE then error('backend write error') end
                    end)
                    s:Write('hello')
                end)
                return tostring(ok) .. '|' .. type(err) .. '|' .. tostring(err)
            ");
            r.String.ShouldStartWith("false|string|");
            r.String.ShouldContain("backend write error");
        }

        [Fact]
        public async Task Stream_BackendSeekError_PropagatesViaPcall()
        {
            using KitsuneEngine engine = new();

            // lua_call_nohook on SETPOS dispatch means a backend error bubbles up.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local OPEN, CLOSE, SETPOS = 0, 1, 6
                local ok, err = pcall(function()
                    local s = Stream.New(function(op)
                        if op == OPEN then return 4 end
                        if op == CLOSE then return true end
                        if op == SETPOS then error('backend seek error') end
                    end)
                    s:Seek(5)
                end)
                return tostring(ok) .. '|' .. type(err) .. '|' .. tostring(err)
            ");
            r.String.ShouldStartWith("false|string|");
            r.String.ShouldContain("backend seek error");
        }

        [Fact]
        public async Task Stream_BackendOpen_NonNumber_GivesCleanError()
        {
            using KitsuneEngine engine = new();

            // NewStream uses lua_pcall_nohook on OPEN with explicit recovery:
            // a non-number return produces "Backend function failed to open".
            LuaValue r = await engine.ExecuteStringAsync(@"
                local ok, err = pcall(Stream.New, function(op) return 'not_a_number' end)
                return tostring(ok) .. '|' .. tostring(err)
            ");
            r.String.ShouldStartWith("false|");
            r.String.ShouldContain("Backend function failed to open");
        }

        [Fact]
        public async Task Stream_BackendOpen_ZeroCaps_GivesCleanError()
        {
            using KitsuneEngine engine = new();

            // Returning 0 caps (no operations supported) is treated as failure.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local ok, err = pcall(Stream.New, function(op) return 0 end)
                return tostring(ok) .. '|' .. tostring(err)
            ");
            r.String.ShouldStartWith("false|");
            r.String.ShouldContain("Backend function failed to open");
        }

        [Fact]
        public async Task Stream_BackendOpen_Throws_GivesCleanError()
        {
            using KitsuneEngine engine = new();

            // A throw during OPEN is caught by the protected call in NewStream and
            // reported as "Backend function failed to open" (original message is lost
            // intentionally; the non-number return check fires on the error object).
            LuaValue r = await engine.ExecuteStringAsync(@"
                local ok, err = pcall(Stream.New, function(op) error('boom') end)
                return tostring(ok) .. '|' .. tostring(err)
            ");
            r.String.ShouldStartWith("false|");
            r.String.ShouldContain("Backend function failed to open");
        }

        // Stream.Open (file backend)
        [Fact]
        public async Task Stream_Open_WriteRead_RoundTrip()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local path = FileSystem.GetTempFileName() .. '_kitsune_stream_rw.bin'
                local w = Stream.Open(path, 'wb')
                w:Write('hello file stream')
                w:Close()
                local r = Stream.Open(path, 'rb')
                local data = r:Read()
                r:Close()
                os.remove(path)
                return data
            ");
            r.String.ShouldBe("hello file stream");
        }

        [Fact]
        public async Task Stream_Open_Info_ContainsNameAndType()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local path = FileSystem.GetTempFileName() .. '_kitsune_stream_info.bin'
                local w = Stream.Open(path, 'wb')
                local _, info = w:GetInfo()
                w:Close()
                os.remove(path)
                return 'name==path=' .. tostring(info.name == path) .. '|' .. tostring(info.type)
            ");
            r.String.ShouldBe("name==path=true|file");
        }

        [Fact]
        public async Task Stream_Open_Seek_UpdatesPosition()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local path = FileSystem.GetTempFileName() .. '_kitsune_stream_seek.bin'
                local w = Stream.Open(path, 'wb')
                w:Write('ABCDEF')
                w:Seek(2)
                local p = w:pos()
                w:Close()
                os.remove(path)
                return tostring(p)
            ");
            r.String.ShouldBe("2");
        }

        [Fact]
        public async Task Stream_Open_Len_ReturnsFileSizeWithoutMovingCursor()
        {
            using KitsuneEngine engine = new();

            // s:len() on a file stream must return the total file byte count and
            // must not disturb the read cursor.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local path = FileSystem.GetTempFileName() .. '_kitsune_stream_len.bin'
                local w = Stream.Open(path, 'wb')
                w:Write('ABCDEF')
                w:Close()
                local r = Stream.Open(path, 'rb')
                r:Seek(2)
                local len = r:len()
                local pos = r:pos()
                r:Close()
                os.remove(path)
                return tostring(len) .. ':' .. tostring(pos)
            ");
            r.String.ShouldBe("6:2");
        }

        [Fact]
        public async Task Stream_Open_Info_LenMatchesFileSize()
        {
            using KitsuneEngine engine = new();

            // GetInfo().len for a file stream must equal the actual file byte count
            // and must not change the cursor position.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local path = FileSystem.GetTempFileName() .. '_kitsune_stream_infolen.bin'
                local w = Stream.Open(path, 'wb')
                w:Write('hello')
                w:Close()
                local r = Stream.Open(path, 'rb')
                r:Seek(3)
                local _, info = r:GetInfo()
                local pos = r:pos()
                r:Close()
                os.remove(path)
                return tostring(info.len) .. ':' .. tostring(pos)
            ");
            r.String.ShouldBe("5:3");
        }

        [Fact]
        public async Task Stream_Open_NonexistentFile_RaisesError()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local ok, err = pcall(Stream.Open, 'nonexistent_kitsune_xyz_abc_1234567890.bin', 'rb')
                return tostring(ok) .. '|' .. tostring(err)
            ");
            r.String.ShouldStartWith("false|");
            r.String.ShouldContain("Stream.Open");
        }

        [Fact]
        public async Task Stream_Open_ReadMode_BlocksWrite()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local path = FileSystem.GetTempFileName() .. '_kitsune_stream_caps.bin'
                local w = Stream.Open(path, 'wb')
                w:Write('x')
                w:Close()
                local s = Stream.Open(path, 'rb')
                local result = s:Write('y')
                s:Close()
                os.remove(path)
                return tostring(result)
            ");

            // Write is documented to return the bytes written, 0 on failure.
            r.String.ShouldBe("0");
        }

        // Stream (module API)
        [Fact]
        public async Task Stream_Seek_AllowsMultipleReads()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New()
                s:Write('reread')
                s:Seek(0)
                local first = s:Read()
                s:Seek(0)
                local second = s:Read()
                return tostring(first == second)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Stream_Len_ReflectsWrittenBytes()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New()
                s:Write('abc')
                return tostring(s:len())
            ");
            r.String.ShouldBe("3");
        }

        [Fact]
        public async Task Stream_Pos_AdvancesAfterRead()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New()
                s:Write('abcde')
                s:Seek(0)
                s:Read(2)
                return tostring(s:pos())
            ");
            r.String.ShouldBe("2");
        }

        [Fact]
        public async Task Stream_Read_PartialLength_ThenRemainder()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New('hello world')
                s:Seek(0)
                local first = s:Read(5)
                local rest  = s:Read()
                return first .. ':' .. rest
            ");
            r.String.ShouldBe("hello: world");
        }

        [Fact]
        public async Task Stream_ReadByte_AtEnd_ReturnsNegativeOne()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New()
                s:WriteByte(1)
                s:Seek(0)
                s:ReadByte()
                return tostring(s:ReadByte())
            ");
            r.String.ShouldBe("-1");
        }

        [Fact]
        public async Task Stream_PeekByte_ReturnsValueAndLeavesPos()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New('ABC')
                s:Seek(0)
                local peeked = s:PeekByte()
                return tostring(peeked) .. ':' .. tostring(s:pos())
            ");
            r.String.ShouldBe("65:0");  // 'A' == 65, pos unchanged
        }

        [Fact]
        public async Task Stream_MultipleNumericTypes_InSequence()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New()
                s:WriteShort(100)
                s:WriteInt(200)
                s:WriteLong(300)
                s:Seek(0)
                return tostring(s:ReadShort()) .. ':' .. tostring(s:ReadInt()) .. ':' .. tostring(s:ReadLong())
            ");
            r.String.ShouldBe("100:200:300");
        }

        // CSV
        [Fact]
        public async Task CSV_DecodeString_ParsesRows()
        {
            using KitsuneEngine engine = new();

            // Count rows with ipairs to avoid # unreliability on non-sequence tables.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = CSV.New():Decode('a,b,c\n1,2,3')
                local count = 0
                for _ in ipairs(t.Rows) do count = count + 1 end
                return tostring(count == 2)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task CSV_DecodeString_EmptyInput_ZeroRows()
        {
            using KitsuneEngine engine = new();

            // Decode("") must return an empty Rows table (zero rows).
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = CSV.New():Decode('')
                local count = 0
                for _ in ipairs(t.Rows) do count = count + 1 end
                return tostring(count == 0)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task CSV_DecodeString_RowValues_AccessibleAsStrings()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = CSV.New():Decode('hello,world')
                return tostring(t.Rows[1][1])
            ");
            r.String.ShouldBe("hello");
        }

        [Fact]
        public async Task CSV_Decode_AsciiCell_IsPlainString()
        {
            using KitsuneEngine engine = new();

            // ASCII-only cells take the fast path and come back as plain Lua strings.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = CSV.New():Decode('hello,42,2024-01-01')
                return type(t.Rows[1][1]) .. '|' .. type(t.Rows[1][2]) .. '|' .. type(t.Rows[1][3])
            ");
            r.String.ShouldBe("string|string|string");
        }

        [Fact]
        public async Task CSV_Decode_Utf8Bom_IsStripped()
        {
            using KitsuneEngine engine = new();

            // Excel's "CSV UTF-8" files start with a BOM; it must not end up in the first header,
            // for string input or when the BOM itself is split across supplier chunks.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local text = '\xef\xbb\xbfName,Age\n\xc3\x85sa,30\n'
                local t = CSV.New(','):Decode(text)
                local chunks = { '\xef\xbb', '\xbfName,Age\n', '\xc3\x85sa,30\n' }
                local i = 0
                local first
                for row in CSV.New(','):DecodeFromFunction(function() i = i + 1; return chunks[i] end) do
                    first = first or row[1]
                end
                return tostring(t.Rows[1][1]) .. '|' .. tostring(t.Rows[2][1]) .. '|' .. tostring(first)
            ");
            r.String.ShouldBe("Name|Åsa|Name");
        }

        [Fact]
        public async Task CSV_DecodeFromFunction_CharacterSplitAcrossChunks_IsPreserved()
        {
            using KitsuneEngine engine = new();

            // 'é' (C3 A9) is split between two chunks, '测' (E6 B5 8B) is spread over three,
            // one of them a single byte on its own.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local chunks = { 'a,caf\xc3', '\xa9\nb,\xe6', '\xb5', '\x8b\n' }
                local i = 0
                local rows = {}
                for row in CSV.New(','):DecodeFromFunction(function() i = i + 1; return chunks[i] end) do
                    rows[#rows + 1] = row[2]
                end
                return #rows .. '|' .. tostring(rows[1]) .. '|' .. tostring(rows[2])
            ");
            r.String.ShouldBe("2|café|测");
        }

        [Fact]
        public async Task CSV_DecodeFromStream_CharacterAcrossReadBoundary_IsPreserved()
        {
            using KitsuneEngine engine = new();

            // A stream that delivers data piece by piece (like a network stream) splits
            // 'é' between two reads. Opcodes: 0 = open (capability 1 = read), 1 = close, 2 = read.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local chunks = { 'h,v\ncaf\xc3', '\xa9,x\n' }
                local idx = 0
                local s = Stream.New(function(op)
                    if op == 0 then return 1 end
                    if op == 1 then return true end
                    if op == 2 then
                        idx = idx + 1
                        return chunks[idx]
                    end
                end)
                local rows = {}
                for row in CSV.New(','):DecodeFromFunction(s) do
                    rows[#rows + 1] = row
                end
                return #rows .. '|' .. tostring(rows[2] and rows[2][1]) .. '|' .. tostring(rows[2] and rows[2][2])
            ");
            r.String.ShouldBe("2|café|x");
        }

        [Fact]
        public async Task CSV_DecodeFromFunction_TruncatedCharacterAtEnd_BecomesReplacementChar()
        {
            using KitsuneEngine engine = new();

            // Input that ends mid-character must not hang or drop the row.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local chunks = { 'a,b\xc3' }
                local i = 0
                local rows = {}
                for row in CSV.New(','):DecodeFromFunction(function() i = i + 1; return chunks[i] end) do
                    rows[#rows + 1] = row[2]
                end
                return #rows .. '|' .. tostring(rows[1])
            ");
            r.String.ShouldBe("1|b�");
        }

        [Fact]
        public async Task CSV_Decode_NonAsciiCell_IsUtf8String()
        {
            using KitsuneEngine engine = new();

            // Cells containing characters above U+007F (including a surrogate pair) must come
            // back as plain UTF-8 strings, identical to the input bytes.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local input = 'caf\xc3\xa9,plain,\xf0\x9f\x98\x80'
                local t = CSV.New():Decode(input)
                return type(t.Rows[1][1]) .. '|' .. tostring(t.Rows[1][1]) .. '|' .. type(t.Rows[1][2]) .. '|'
                    .. type(t.Rows[1][3]) .. '|' .. tostring(t.Rows[1][3])
            ");
            r.String.ShouldBe("string|café|string|string|😀");
        }

        [Fact]
        public async Task CSV_DecodeString_MultipleColumnsPerRow()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = CSV.New():Decode('a,b,c')
                local row = t.Rows[1]
                return tostring(tostring(row[1]) .. ':' .. tostring(row[2]) .. ':' .. tostring(row[3]))
            ");
            r.String.ShouldBe("a:b:c");
        }

        [Fact]
        public async Task CSV_DecodeString_MultipleRows_CorrectCount()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = CSV.New():Decode('r1c1,r1c2\nr2c1,r2c2\nr3c1,r3c2')
                local count = 0
                for _ in ipairs(t.Rows) do count = count + 1 end
                return tostring(count == 3)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task CSV_DecodeString_QuotedField_StripsQuotes()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = CSV.New():Decode('""hello"",""world""')
                return tostring(t.Rows[1][1]) .. '|' .. tostring(t.Rows[1][2])
            ");
            r.String.ShouldBe("hello|world");
        }

        [Fact]
        public async Task CSV_DecodeString_QuotedFieldWithEmbeddedDelimiter_PreservesContent()
        {
            using KitsuneEngine engine = new();

            // A comma inside quotes must not split the field.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = CSV.New():Decode('""hello, world"",end')
                return tostring(tostring(t.Rows[1][1]) == 'hello, world')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task CSV_DecodeString_QuotedFieldWithEscapedQuote_ProducesLiteralQuote()
        {
            using KitsuneEngine engine = new();

            // RFC 4180 escaped quote: "" inside a quoted field ? single ".
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = CSV.New():Decode('""say """"hi"""""",end')
                return tostring(tostring(t.Rows[1][1]) == 'say ""hi""')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task CSV_DecodeString_FieldWithLeadingWhitespace_WhitespaceIsStripped()
        {
            using KitsuneEngine engine = new();

            // The first non-space character after SkipForwards must be kept ("hello", not "ello").
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = CSV.New():Decode(' hello, world')
                return tostring(t.Rows[1][1]) .. '|' .. tostring(t.Rows[1][2])
            ");
            r.String.ShouldBe("hello|world");
        }

        [Fact]
        public async Task CSV_DecodeString_EmptyField_PreservesEmptyCell()
        {
            using KitsuneEngine engine = new();

            // a,,b produces three fields; the middle one is empty.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = CSV.New():Decode('a,,b')
                local row = t.Rows[1]
                return tostring(row[1]) .. '|' .. tostring(row[2]) .. '|' .. tostring(row[3])
            ");
            r.String.ShouldBe("a||b");
        }

        [Fact]
        public async Task CSV_DecodeString_ResultHasCommentsKey()
        {
            using KitsuneEngine engine = new();

            // The returned table always has a Comments key even when there are none.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = CSV.New():Decode('a,b')
                return tostring(type(t.Comments) == 'table')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task CSV_DecodeString_CommentLine_IsExtractedAndExcludedFromRows()
        {
            using KitsuneEngine engine = new();

            // Lines starting with * are treated as comments and placed in t.Comments.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = CSV.New():Decode('* this is a comment\na,b')
                local commentCount = 0
                for _ in ipairs(t.Comments) do commentCount = commentCount + 1 end
                local rowCount = 0
                for _ in ipairs(t.Rows) do rowCount = rowCount + 1 end
                return commentCount .. '|' .. rowCount
            ");
            r.String.ShouldBe("1|1");
        }

        [Fact]
        public async Task CSV_DecodeString_MultipleCommentLines_AllExtracted()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = CSV.New():Decode('* line one\n* line two\na,b')
                local count = 0
                for _ in ipairs(t.Comments) do count = count + 1 end
                return tostring(count == 2)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task CSV_DecodeString_CustomDelimiter_SplitsOnSemicolon()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = CSV.New(';'):Decode('a;b;c')
                local row = t.Rows[1]
                return tostring(row[1]) .. '|' .. tostring(row[2]) .. '|' .. tostring(row[3])
            ");
            r.String.ShouldBe("a|b|c");
        }

        [Fact]
        public async Task CSV_DecodeString_CrLfLineEnding_ParsedAsOneRow()
        {
            using KitsuneEngine engine = new();

            // \r\n (Windows CRLF) must produce the same row count as \n alone.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = CSV.New():Decode('a,b\r\nc,d')
                local count = 0
                for _ in ipairs(t.Rows) do count = count + 1 end
                return count .. '|' .. tostring(t.Rows[1][1]) .. '|' .. tostring(t.Rows[2][1])
            ");
            r.String.ShouldBe("2|a|c");
        }

        [Fact]
        public async Task CSV_Encode_SimpleTable_ProducesCorrectString()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return CSV.New():Encode({{'a', 'b'}, {'c', 'd'}})");
            r.String.ShouldBe("a,b\nc,d");
        }

        [Fact]
        public async Task CSV_Encode_FieldWithDelimiter_IsQuotedAndRoundTrips()
        {
            using KitsuneEngine engine = new();

            // A field containing the delimiter must be quoted; decoding must recover the original value.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local csv = CSV.New()
                local encoded = csv:Encode({{'hello, world', 'end'}})
                local decoded = csv:Decode(encoded)
                return tostring(decoded.Rows[1][1]) .. '|' .. tostring(decoded.Rows[1][2])
            ");
            r.String.ShouldBe("hello, world|end");
        }

        [Fact]
        public async Task CSV_Encode_CustomDelimiter_UsedInOutput()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local csv = CSV.New(';')
                local encoded = csv:Encode({{'a', 'b', 'c'}})
                local decoded = csv:Decode(encoded)
                return tostring(decoded.Rows[1][1]) .. '|' .. tostring(decoded.Rows[1][3])
            ");
            r.String.ShouldBe("a|c");
        }

        [Fact]
        public async Task CSV_Encode_LeadingSpaceField_RoundTrips()
        {
            using KitsuneEngine engine = new();

            // SkipForwards strips leading whitespace on decode. Encode must quote
            // fields whose value starts with a space or tab so the whitespace lands
            // inside the quotes and is preserved across a decode round-trip.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local csv = CSV.New()
                local tab = '\9'
                local rows = {{' leading space', 'normal', tab .. 'leading tab'}}
                local encoded = csv:Encode(rows)
                local decoded = csv:Decode(encoded)
                local r1 = tostring(decoded.Rows[1][1])
                local r2 = tostring(decoded.Rows[1][2])
                local r3 = tostring(decoded.Rows[1][3])
                return r1 .. '|' .. r2 .. '|' .. r3
            ");
            r.String.ShouldBe(" leading space|normal|\tleading tab");
        }

        [Fact]
        public async Task CSV_Encode_FieldWithEmbeddedQuote_RoundTrips()
        {
            using KitsuneEngine engine = new();

            // RFC 4180: a " inside a quoted field is escaped as ""; Encode must produce
            // that and Decode must recover the original single ".
            LuaValue r = await engine.ExecuteStringAsync(@"
                local csv = CSV.New()
                local rows = {{'say ""hi""', 'end'}}
                local encoded = csv:Encode(rows)
                local decoded = csv:Decode(encoded)
                return tostring(decoded.Rows[1][1]) .. '|' .. tostring(decoded.Rows[1][2])
            ");
            r.String.ShouldBe("say \"hi\"|end");
        }

        [Fact]
        public async Task CSV_Encode_FieldWithEmbeddedNewline_IsQuoted()
        {
            using KitsuneEngine engine = new();

            // A field containing \n must be quoted so the newline is not treated as a
            // row separator on decode.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local csv = CSV.New()
                local rows = {{'line1\nline2', 'after'}}
                local encoded = csv:Encode(rows)
                local decoded = csv:Decode(encoded)
                return tostring(decoded.Rows[1][1]) .. '|' .. tostring(decoded.Rows[1][2])
            ");
            r.String.ShouldBe("line1\nline2|after");
        }

        [Fact]
        public async Task CSV_Decode_BooleanTrue_TriggersAutoDetect()
        {
            using KitsuneEngine engine = new();

            // ParseDelimiter accepts boolean true as the auto-detect signal, identical
            // to passing the string "auto".
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = CSV.New(true):Decode('a;b;c\n1;2;3')
                return tostring(t.Rows[1][1]) .. '|' .. tostring(t.Rows[2][3])
            ");
            r.String.ShouldBe("a|3");
        }

        [Fact]
        public async Task CSV_Decode_IntegerCodepointDelimiter_UsedCorrectly()
        {
            using KitsuneEngine engine = new();

            // ParseDelimiter accepts an integer codepoint (59 = ';').
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = CSV.New(59):Decode('a;b;c')
                return tostring(t.Rows[1][1]) .. '|' .. tostring(t.Rows[1][3])
            ");
            r.String.ShouldBe("a|c");
        }

        [Fact]
        public async Task CSV_New_NoArgs_Encode_FallsBackToComma()
        {
            using KitsuneEngine engine = new();

            // CSV.New() binds "auto" as the delimiter. Encode with "auto" has no
            // meaningful input to sniff from, so it must fall back to comma.
            LuaValue r = await engine.ExecuteStringAsync("return CSV.New():Encode({{'a', 'b', 'c'}})");
            r.String.ShouldBe("a,b,c");
        }

        [Fact]
        public async Task CSV_Decode_AutoDetect_CommaInput_DetectsCorrectly()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = CSV.New():Decode('a,b,c\n1,2,3')
                return tostring(t.Rows[1][1]) .. '|' .. tostring(t.Rows[1][3]) .. '|' .. tostring(t.Rows[2][1])
            ");
            r.String.ShouldBe("a|c|1");
        }

        [Fact]
        public async Task CSV_Decode_AutoDetect_SemicolonInput_DetectsCorrectly()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = CSV.New():Decode('a;b;c\n1;2;3')
                return tostring(t.Rows[1][1]) .. '|' .. tostring(t.Rows[1][3]) .. '|' .. tostring(t.Rows[2][2])
            ");
            r.String.ShouldBe("a|c|2");
        }

        [Fact]
        public async Task CSV_Decode_AutoDetect_TabInput_DetectsCorrectly()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = CSV.New():Decode('a\tb\tc\n1\t2\t3')
                return tostring(t.Rows[1][1]) .. '|' .. tostring(t.Rows[1][3])
            ");
            r.String.ShouldBe("a|c");
        }

        [Fact]
        public async Task CSV_New_Encode_UsesSpecifiedDelimiter()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return CSV.New(';'):Encode({{'a', 'b', 'c'}})");
            r.String.ShouldBe("a;b;c");
        }

        [Fact]
        public async Task CSV_DecodeFromFunction_AutoDetect_DetectsSemicolon()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local sent = false
                local rows = {}
                for row in CSV.New():DecodeFromFunction(function()
                    if sent then return nil end
                    sent = true
                    return 'a;b;c\n1;2;3'
                end) do
                    table.insert(rows, tostring(row[1]) .. ':' .. tostring(row[3]))
                end
                return table.concat(rows, '|')
            ");
            r.String.ShouldBe("a:c|1:3");
        }

        [Fact]
        public async Task CSV_DecodeFromFunction_AutoDetect_AccumulatesChunksForSniff()
        {
            using KitsuneEngine engine = new();

            // Without buffering the sniff would run on only the first
            // chunk ("hello") which contains no delimiter at all and would fall
            // back to comma.  With buffering the iterator keeps pulling chunks
            // until it sees a newline, giving SniffDelimiter enough context to
            // correctly identify the semicolon delimiter.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local chunks = { 'hello', ';world', '\ngoodbye;world' }
                local idx = 0
                local rows = {}
                for row in CSV.New():DecodeFromFunction(function()
                    idx = idx + 1
                    return chunks[idx]
                end) do
                    table.insert(rows, row)
                end
                return #rows .. '|' .. tostring(rows[1][1]) .. '|' .. tostring(rows[1][2]) .. '|'
                    .. tostring(rows[2][1]) .. '|' .. tostring(rows[2][2])
            ");
            r.String.ShouldBe("2|hello|world|goodbye|world");
        }

        [Fact]
        public async Task CSV_New_NoArgs_DecodeFromFunction_AutoDetects()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local csv = CSV.New()
                local sent = false
                local rows = {}
                for row in csv:DecodeFromFunction(function()
                    if sent then return nil end
                    sent = true
                    return 'x|y|z'
                end) do
                    table.insert(rows, tostring(row[1]) .. ':' .. tostring(row[3]))
                end
                return table.concat(rows, '|')
            ");
            r.String.ShouldBe("x:z");
        }

        [Fact]
        public async Task CSV_DecodeFromFunction_ChunkedStringInput_YieldsAllRows()
        {
            using KitsuneEngine engine = new();

            // Chunks deliberately cross field and row boundaries to verify the
            // stream refill logic handles mid-field and mid-row chunk splits.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local data = 'a,b,c\n1,2,3\n4,5,6'
                local pos  = 1
                local rows = {}
                for row in CSV.New():DecodeFromFunction(function()
                    if pos > #data then return nil end
                    local chunk = data:sub(pos, pos + 3)
                    pos = pos + 4
                    return chunk
                end) do
                    table.insert(rows, tostring(row[1]) .. ':' .. tostring(row[2]) .. ':' .. tostring(row[3]))
                end
                return table.concat(rows, '|')
            ");
            r.String.ShouldBe("a:b:c|1:2:3|4:5:6");
        }

        [Fact]
        public async Task CSV_DecodeFromFunction_NilTerminates_FinalRowWithoutNewline()
        {
            using KitsuneEngine engine = new();

            // The last row has no trailing newline; the nil from the supplier must
            // flush the in-progress row cleanly.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local sent = false
                local rows = {}
                for row in CSV.New():DecodeFromFunction(function()
                    if sent then return nil end
                    sent = true
                    return 'hello,world'
                end) do
                    table.insert(rows, tostring(row[1]) .. ':' .. tostring(row[2]))
                end
                return table.concat(rows, '|')
            ");
            r.String.ShouldBe("hello:world");
        }

        [Fact]
        public async Task CSV_DecodeFromFunction_CustomDelimiter_Respected()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local sent = false
                local rows = {}
                for row in CSV.New(';'):DecodeFromFunction(function()
                    if sent then return nil end
                    sent = true
                    return 'a;b;c'
                end) do
                    table.insert(rows, tostring(row[1]) .. ':' .. tostring(row[2]) .. ':' .. tostring(row[3]))
                end
                return table.concat(rows, '|')
            ");
            r.String.ShouldBe("a:b:c");
        }

        [Fact]
        public async Task CSV_DecodeFromFunction_Stream_ParsesRows()
        {
            using KitsuneEngine engine = new();

            // A LuaStream can be passed directly instead of a supplier function;
            // data is pulled in 4 KiB chunks so no full read-into-memory occurs.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New('a,b,c\n1,2,3\n4,5,6')
                local rows = {}
                for row in CSV.New():DecodeFromFunction(s) do
                    table.insert(rows, tostring(row[1]) .. ':' .. tostring(row[2]) .. ':' .. tostring(row[3]))
                end
                return table.concat(rows, '|')
            ");
            r.String.ShouldBe("a:b:c|1:2:3|4:5:6");
        }

        [Fact]
        public async Task CSV_DecodeFromFunction_Stream_CustomDelimiter_Respected()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New('a;b;c\n1;2;3')
                local rows = {}
                for row in CSV.New(';'):DecodeFromFunction(s) do
                    table.insert(rows, tostring(row[1]) .. ':' .. tostring(row[3]))
                end
                return table.concat(rows, '|')
            ");
            r.String.ShouldBe("a:c|1:3");
        }

        [Fact]
        public async Task CSV_DecodeFromFunction_Stream_KeepsStreamAliveWithoutExplicitVariable()
        {
            using KitsuneEngine engine = new();

            // The stream is passed inline with no variable holding it; the iterator
            // closure must keep it alive through GC so all rows are produced.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local rows = {}
                for row in CSV.New():DecodeFromFunction(Stream.New('x,y\nz,w')) do
                    table.insert(rows, tostring(row[1]) .. ':' .. tostring(row[2]))
                end
                return table.concat(rows, '|')
            ");
            r.String.ShouldBe("x:y|z:w");
        }

        // Mutex
        [Fact]
        public async Task Mutex_Open_LockAndUnlock_Succeeds()
        {
            using KitsuneEngine engine = TestRun.NewEngine();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m = Mutex.Open('KitsuneTestMutex_Util_' .. RUN_ID)
                local ok = m:Lock(500)
                m:Unlock()
                return tostring(ok == true)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Mutex_Info_ReturnsNameAndLockedState()
        {
            using KitsuneEngine engine = TestRun.NewEngine();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local mutexName = 'KitsuneInfoMutex_Util_' .. RUN_ID
                local m = Mutex.Open(mutexName)
                m:Lock(100)
                local locked, name = m:Info()
                m:Unlock()
                return 'locked=' .. tostring(locked) .. '|name==mutexName=' .. tostring(name == mutexName)
            ");
            r.String.ShouldBe("locked=true|name==mutexName=true");
        }

        [Fact]
        public async Task Mutex_Lock_ZeroTimeout_SucceedsWhenFree()
        {
            using KitsuneEngine engine = TestRun.NewEngine();

            // Lock(0) is a non-blocking trylock; must succeed when nobody holds the mutex.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m = Mutex.Open('KitsuneTestMutex_ZeroTO_' .. RUN_ID)
                local ok = m:Lock(0)
                if ok then m:Unlock() end
                return tostring(ok == true)
            ");
            r.String.ShouldBe("true");
        }

        // FileSystem
        [Fact]
        public async Task FileSystem_CurrentDirectory_ReturnsNonEmptyString()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return FileSystem.CurrentDirectory()");
            r.String.ShouldBe(Directory.GetCurrentDirectory());
        }

        [Fact]
        public async Task FileSystem_GetTempFileName_ReturnsValidPath()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return FileSystem.GetTempFileName()");
            string path = r.String.ShouldNotBeNull();
            try
            {
                Path.IsPathRooted(path).ShouldBeTrue();
                File.Exists(path).ShouldBeTrue();
            }
            finally
            {
                File.Delete(path);
            }
        }

        // GetSpecialFolder is only registered on Windows.
        [WindowsOnlyFact]
        public async Task FileSystem_GetSpecialFolder_Default_IsExistingDesktopDirectory()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return FileSystem.GetSpecialFolder()");
            string path = r.String.ShouldNotBeNull();
            Path.IsPathRooted(path).ShouldBeTrue();
            path.EndsWith('\\').ShouldBeFalse();
            string.Equals(path, Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), StringComparison.OrdinalIgnoreCase)
                .ShouldBeTrue($"expected the desktop directory, got {path}");
            Directory.Exists(path).ShouldBeTrue();
        }

        [WindowsOnlyFact]
        public async Task FileSystem_GetSpecialFolder_NoArgument_EqualsDesktopDirectoryCsidl()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(
                "return tostring(FileSystem.GetSpecialFolder() == FileSystem.GetSpecialFolder(0x10))");
            r.String.ShouldBe("true");
        }

        [WindowsOnlyFact]
        public async Task FileSystem_GetSpecialFolder_KnownCsidls_MatchTheOperatingSystemFolders()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                return FileSystem.GetSpecialFolder(0x1a)
                    .. '|' .. FileSystem.GetSpecialFolder(0x1c)
                    .. '|' .. FileSystem.GetSpecialFolder(0x23)
            ");
            string[] folders = r.String!.Split('|');
            folders.Length.ShouldBe(3);
            string.Equals(folders[0], Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), StringComparison.OrdinalIgnoreCase)
                .ShouldBeTrue($"ApplicationData: {folders[0]}");
            string.Equals(folders[1], Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), StringComparison.OrdinalIgnoreCase)
                .ShouldBeTrue($"LocalApplicationData: {folders[1]}");
            string.Equals(folders[2], Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), StringComparison.OrdinalIgnoreCase)
                .ShouldBeTrue($"CommonApplicationData: {folders[2]}");
        }

        [WindowsOnlyFact]
        public async Task FileSystem_GetSpecialFolder_UnknownCsidl_ReturnsNil()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return tostring(FileSystem.GetSpecialFolder(0x7777))");
            r.String.ShouldBe("nil");
        }

        [WindowsOnlyFact]
        public async Task FileSystem_GetSpecialFolder_NonNumericArgument_Throws()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local ok, err = pcall(FileSystem.GetSpecialFolder, 'desktop')
                return tostring(ok) .. '|' .. tostring(err):match('number expected, got string')
            ");
            r.String.ShouldBe("false|number expected, got string");
        }

        [Fact]
        public async Task FileSystem_GetDrives_ReturnsList()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("local d = FileSystem.GetDrives(); return type(d) .. '|n>=1=' .. tostring(#d >= 1)");
            r.String.ShouldBe("table|n>=1=true");
        }

        [Fact]
        public async Task FileSystem_GetDrives_EntryHasDriveField()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local d = FileSystem.GetDrives()
                return type(d[1].Drive) .. '|len>0=' .. tostring(#d[1].Drive > 0)
            ");
            r.String.ShouldBe("string|len>0=true");
        }

        [Fact]
        public async Task FileSystem_CreateAndDeleteDirectory_Succeeds()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local dir = FileSystem.GetTempFileName() .. '_kitsune_testdir'
                local ok1 = FileSystem.CreateDirectory(dir)
                local ok2 = FileSystem.RemoveDirectory(dir)
                return tostring(ok1) .. '|' .. tostring(ok2)
            ");
            r.String.ShouldBe("true|true");
        }

        [Fact]
        public async Task FileSystem_Open_WriteAndRead_RoundTrip()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local path = FileSystem.GetTempFileName() .. '_kitsune_open.txt'
                local f = FileSystem.Open(path, 'wb')
                f:write('hello kitsune')
                f:close()
                local g = FileSystem.Open(path, 'rb')
                local data = g:read('*a')
                g:close()
                FileSystem.Delete(path)
                return data
            ");
            r.String.ShouldBe("hello kitsune");
        }

        [Fact]
        public async Task FileSystem_GetFileInfo_ReturnsValidTable()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local path = FileSystem.GetTempFileName() .. '_kitsune_info.txt'
                local f = FileSystem.Open(path, 'wb')
                f:write('abc')
                f:close()
                local info = FileSystem.GetFileInfo(path)
                FileSystem.Delete(path)
                return type(info) .. '|' .. tostring(info.Size) .. '|' .. tostring(info.isFolder)
            ");
            r.String.ShouldBe("table|3|false");
        }

        [Fact]
        public async Task FileSystem_GetFileInfo_MissingPath_ReturnsNil()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local info = FileSystem.GetFileInfo(FileSystem.GetTempFileName() .. '_no_such_file_xyz')
                return tostring(info == nil)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task FileSystem_Copy_CreatesDestination()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local src = FileSystem.GetTempFileName() .. '_kitsune_src.txt'
                local dst = FileSystem.GetTempFileName() .. '_kitsune_dst.txt'
                local f = FileSystem.Open(src, 'wb'); f:write('copy me'); f:close()
                local ok = FileSystem.Copy(src, dst, true)
                local exists = FileSystem.GetFileInfo(dst) ~= nil
                FileSystem.Delete(src)
                FileSystem.Delete(dst)
                return tostring(ok) .. '|' .. tostring(exists)
            ");
            r.String.ShouldBe("true|true");
        }

        // FileSystem.Copy overwrite flag
        [Fact]
        public async Task FileSystem_Copy_WithoutOverwrite_FailsWhenDestinationExists_WithTrueOverwrites()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local a = FileSystem.GetTempFileName()
                local b = FileSystem.GetTempFileName()
                local f = io.open(a, 'wb'); f:write('A'); f:close()
                local g = io.open(b, 'wb'); g:write('B'); g:close()

                local r1 = FileSystem.Copy(a, b)
                local h = io.open(b, 'rb'); local c1 = h:read('a'); h:close()

                local r2 = FileSystem.Copy(a, b, true)
                h = io.open(b, 'rb'); local c2 = h:read('a'); h:close()

                FileSystem.Delete(a)
                FileSystem.Delete(b)
                return tostring(r1) .. '|' .. c1 .. '|' .. tostring(r2) .. '|' .. c2
            ");
            r.String.ShouldBe("false|B|true|A");
        }

        [Fact]
        public async Task FileSystem_Copy_ToNewDestination_WithoutOverwrite_Succeeds()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local a = FileSystem.GetTempFileName()
                local b = a .. '.copy'
                local f = io.open(a, 'wb'); f:write('data'); f:close()
                local ok = FileSystem.Copy(a, b)
                local h = io.open(b, 'rb'); local c = h:read('a'); h:close()
                FileSystem.Delete(a)
                FileSystem.Delete(b)
                return tostring(ok) .. '|' .. c
            ");
            r.String.ShouldBe("true|data");
        }

        // FileInfo timestamps are Unix time
        [Fact]
        public async Task FileSystem_GetFileInfo_WriteTime_IsCloseToOsTime()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local p = FileSystem.GetTempFileName()
                local f = io.open(p, 'wb'); f:write('x'); f:close()
                local now = os.time()
                local info = FileSystem.GetFileInfo(p)
                FileSystem.Delete(p)
                local diff = math.abs(info.Write - now)
                if diff > 5 then return 'off by ' .. diff end
                return 'true'
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task FileSystem_Move_SourceGoneDestinationExists()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local src = FileSystem.GetTempFileName() .. '_kitsune_msrc.txt'
                local dst = FileSystem.GetTempFileName() .. '_kitsune_mdst.txt'
                local f = FileSystem.Open(src, 'wb'); f:write('move me'); f:close()
                local ok = FileSystem.Move(src, dst)
                local srcGone = FileSystem.GetFileInfo(src) == nil
                local dstExists = FileSystem.GetFileInfo(dst) ~= nil
                FileSystem.Delete(dst)
                return tostring(ok) .. '|' .. tostring(srcGone) .. '|' .. tostring(dstExists)
            ");
            r.String.ShouldBe("true|true|true");
        }

        [Fact]
        public async Task FileSystem_Rename_SourceGoneDestinationExists()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local src = FileSystem.GetTempFileName() .. '_kitsune_rsrc.txt'
                local dst = FileSystem.GetTempFileName() .. '_kitsune_rdst.txt'
                local f = FileSystem.Open(src, 'wb'); f:write('rename me'); f:close()
                local ok = FileSystem.Rename(src, dst)
                local srcGone = FileSystem.GetFileInfo(src) == nil
                local dstExists = FileSystem.GetFileInfo(dst) ~= nil
                FileSystem.Delete(dst)
                return tostring(ok) .. '|' .. tostring(srcGone) .. '|' .. tostring(dstExists)
            ");
            r.String.ShouldBe("true|true|true");
        }

        [Fact]
        public async Task FileSystem_Delete_RemovesFile()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local path = FileSystem.GetTempFileName() .. '_kitsune_del.txt'
                local f = FileSystem.Open(path, 'wb'); f:write('delete me'); f:close()
                local ok = FileSystem.Delete(path)
                local gone = FileSystem.GetFileInfo(path) == nil
                return tostring(ok) .. '|' .. tostring(gone)
            ");
            r.String.ShouldBe("true|true");
        }

        [Fact]
        public async Task FileSystem_GetFiles_ReturnsOnlyFiles()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local sep = package.config:sub(1,1)
                local base = FileSystem.GetTempFileName() .. '_kitsune_ls'
                FileSystem.CreateDirectory(base)
                FileSystem.CreateDirectory(base .. sep .. 'subdir')
                local f1 = FileSystem.Open(base .. sep .. 'a.txt', 'wb'); f1:write('a'); f1:close()
                local f2 = FileSystem.Open(base .. sep .. 'b.txt', 'wb'); f2:write('b'); f2:close()
                local files = FileSystem.GetFiles(base)
                FileSystem.Delete(base .. sep .. 'a.txt')
                FileSystem.Delete(base .. sep .. 'b.txt')
                FileSystem.RemoveDirectory(base .. sep .. 'subdir')
                FileSystem.RemoveDirectory(base)
                return tostring(#files == 2)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task FileSystem_NonAsciiNames_ReturnedAsUtf8Strings()
        {
            using KitsuneEngine engine = new();

            // Names come back as plain UTF-8 strings on every platform and
            // round-trip exactly, including characters outside the ANSI code page and a surrogate pair.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local sep = package.config:sub(1,1)
                local dirname = '_kitsune_\xc3\xbc\xe6\xb5\x8b'
                local fname = '\xc3\xa5\xc3\xa4\xc3\xb6_\xe2\x82\xac_\xf0\x9f\x98\x80.txt'
                local base = FileSystem.GetTempFileName() .. dirname
                FileSystem.CreateDirectory(base)
                local f = FileSystem.Open(base .. sep .. fname, 'wb'); f:write('x'); f:close()
                FileSystem.CreateDirectory(base .. sep .. dirname)

                local files = FileSystem.GetFiles(base)
                local dirs = FileSystem.GetDirectories(base)
                local info = FileSystem.GetFileInfo(base .. sep .. fname)
                local names = {}
                for _, e in ipairs(FileSystem.GetAll(base)) do
                    names[e.FileName] = type(e.FileName)
                end

                FileSystem.Delete(base .. sep .. fname)
                FileSystem.RemoveDirectory(base .. sep .. dirname)
                FileSystem.RemoveDirectory(base)

                return table.concat({type(files[1]), tostring(files[1]), type(dirs[1]), tostring(dirs[1]),
                    type(info.FileName), tostring(info.FileName), tostring(names[fname]), tostring(names[dirname]),
                    type(FileSystem.CurrentDirectory())}, '|')
            ");
            r.String.ShouldBe("string|åäö_€_😀.txt|string|_kitsune_ü测|string|åäö_€_😀.txt|string|string|string");
        }

        [Fact]
        public async Task IoOpen_NonAsciiPath_WriteAndRead_RoundTrip()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(NonAsciiPathSetup + @"
                local name = '\xc3\xa5\xc3\xa4\xc3\xb6_\xe2\x82\xac_\xf0\x9f\x98\x80.txt'
                local f = assert(io.open(path(name), 'wb'))
                f:write('hello')
                f:close()
                local g = assert(io.open(path(name)))   -- default mode 'r'
                local data = g:read('a')
                g:close()
                local listed = FileSystem.GetFiles(base)[1]
                cleanup(name)
                return tostring(data) .. '|' .. tostring(listed)
            ");
            r.String.ShouldBe("hello|åäö_€_😀.txt");
        }

        [Fact]
        public async Task IoOpen_MissingFile_ReturnsNilMessageAndErrno()
        {
            using KitsuneEngine engine = new();

            // Same contract as Lua's io.open: nil, "<path>: <error>", errno.
            LuaValue r = await engine.ExecuteStringAsync(NonAsciiPathSetup + @"
                local f, msg, code = io.open(path('missing_\xc3\xa9.txt'))
                local f2, msg2, code2 = FileSystem.Open(path('missing_\xc3\xa9.txt'), 'rb')
                cleanup()
                return tostring(f) .. '|' .. type(msg) .. '|msgHasName='
                    .. tostring(type(msg) == 'string' and msg:find('missing_\xc3\xa9.txt', 1, true) ~= nil)
                    .. '|' .. tostring(math.type(code)) .. '|' .. tostring(f2) .. '|' .. type(msg2) .. '|' .. tostring(math.type(code2))
            ");
            r.String.ShouldBe("nil|string|msgHasName=true|integer|nil|string|integer");
        }

        [Fact]
        public async Task IoOpen_InvalidMode_RaisesError()
        {
            using KitsuneEngine engine = new();

            // An invalid mode must be a Lua error, never reach the CRT (which aborts on Windows).
            LuaValue r = await engine.ExecuteStringAsync(@"
                local ok1 = pcall(io.open, 'x.txt', 'rz')
                local ok2 = pcall(FileSystem.Open, 'x.txt', 'q')
                local ok3 = pcall(FileSystem.Open, 'x.txt', 'rbb')
                return tostring(ok1) .. '|' .. tostring(ok2) .. '|' .. tostring(ok3)
            ");
            r.String.ShouldBe("false|false|false");
        }

        [Fact]
        public async Task IoOpen_RepeatedBinaryFlag_NeverReachesCrtAbort()
        {
            using KitsuneEngine engine = new();

            // io.open accepts Lua's '[rwa]%+?b*', so 'rbb' passes its own check. The MSVC CRT
            // would terminate the process on that mode, so on Windows it must come back as a
            // normal failure (EINVAL) instead; elsewhere fopen accepts it.
            LuaValue r = await engine.ExecuteStringAsync(NonAsciiPathSetup + @"
                local name = 'l\xc3\xa4ge_\xe6\xb5\x8b.txt'
                local f = assert(io.open(path(name), 'wb')); f:write('x'); f:close()
                local g, msg, code = io.open(path(name), 'rbb')
                local result
                if sep == '\\' then
                    result = 'g=' .. tostring(g) .. '|msgHasName=' .. tostring(type(msg) == 'string' and msg:find(name, 1, true) ~= nil)
                        .. '|' .. tostring(math.type(code))
                else
                    result = 'g~=nil=' .. tostring(g ~= nil) .. '|' .. tostring(g and g:read('a'))
                    if g then g:close() end
                end
                cleanup(name)
                return result
            ");
            r.String.ShouldBe(OperatingSystem.IsWindows() ? "g=nil|msgHasName=true|integer" : "g~=nil=true|x");
        }

        [Fact]
        public async Task StreamOpen_NonAsciiPath_ReadsFile()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(NonAsciiPathSetup + @"
                local name = 'str\xc3\xa9am_\xe6\xb5\x8b.bin'
                local f = assert(FileSystem.Open(path(name), 'wb'))
                f:write('stream data')
                f:close()
                local s = Stream.Open(path(name), 'rb')
                local data = s:Read()
                s:Close()
                cleanup(name)
                return tostring(data == 'stream data')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task ImageAndSound_NonAsciiPath_SaveAndOpen()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(NonAsciiPathSetup + @"
                local imgName = 'bild_\xc3\xa5\xe2\x82\xac.png'
                local img = Image.New(3, 2)
                img:SetPixel(1, 1, 10, 20, 30, 255)
                img:Save(path(imgName))
                local img2 = Image.Open(path(imgName))
                local _, g = img2:GetPixel(1, 1)

                local sndName = 'ljud_\xc3\xb6\xe6\xb5\x8b.wav'
                local snd = Sound.Tone(8000, 1, 800, 440)
                snd:Save(path(sndName))
                local snd2 = Sound.Open(path(sndName))

                cleanup(imgName, sndName)
                return img2:GetWidth() .. '|' .. tostring(g) .. '|' .. snd2:GetFrameCount()
            ");
            r.String.ShouldBe("3|20|800");
        }

        // Standard Lua library, non-ASCII paths
        // The test host is a plain .NET process (no UTF-8 activeCodePage manifest), so on
        // Windows these only pass when Lua's io/os/package libraries use the wide CRT.
        [Fact]
        public async Task IoLines_NonAsciiPath_ReadsLinesAndClosesFile()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(NonAsciiPathSetup + @"
                local name = 'rader_\xc3\xa5\xe6\xb5\x8b_\xf0\x9f\x98\x80.txt'
                local f = assert(io.open(path(name), 'wb'))
                f:write('one\ntwo\nthree\n')
                f:close()

                local lines = {}
                for line in io.lines(path(name)) do lines[#lines + 1] = line end

                -- Read formats are passed on: 'L' keeps the newline, a number reads that many bytes.
                local kept, chunks = {}, {}
                for line in io.lines(path(name), 'L') do kept[#kept + 1] = line end
                for a, b in io.lines(path(name), 2, 1) do chunks[#chunks + 1] = a .. '|' .. (b or '') end

                -- Breaking out of the loop closes the file too (it is the loop's to-be-closed
                -- value), so it can be deleted right away; on Windows an open file can't be.
                local first
                for line in io.lines(path(name)) do first = line; break end

                -- io.lines closes the file at the end, so it can be deleted afterwards.
                local removed = os.remove(path(name))
                local ok, err = pcall(io.lines, path('saknas_\xc3\xa9.txt'))
                FileSystem.RemoveDirectory(base)
                return #lines .. '|' .. tostring(lines[1]) .. '|' .. tostring(lines[3]) .. '|' .. #kept .. '|' .. tostring(kept[2])
                    .. '|' .. tostring(chunks[1]) .. '|' .. tostring(chunks[2]) .. '|' .. tostring(first) .. '|' .. tostring(removed)
                    .. '|' .. tostring(ok) .. '|' .. tostring(type(err) == 'string' and err:find('saknas_\xc3\xa9.txt', 1, true) ~= nil)
            ");
            r.String.ShouldBe("3|one|three|3|two\n|on|e|\nt|w|one|true|false|true");
        }

        [Fact]
        public async Task IoInputOutput_NonAsciiPath_WriteAndRead()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(NonAsciiPathSetup + @"
                local name = 'ut_\xc5\x81\xc3\xb6d\xc5\xba.txt'
                io.output(path(name))
                io.write('first\n', 'second\n')
                io.close()
                io.output(io.stdout)

                io.input(path(name))
                local a = io.read('l')
                local b = io.read('l')
                io.close(io.input())
                io.input(io.stdin)

                cleanup(name)
                return tostring(a) .. '|' .. tostring(b)
            ");
            r.String.ShouldBe("first|second");
        }

        [Fact]
        public async Task OsRenameRemove_NonAsciiPath()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(NonAsciiPathSetup + @"
                local from = 'f\xc3\xb6re_\xe6\xb5\x8b.txt'
                local to = 'efter_\xe2\x82\xac_\xf0\x9f\x98\x80.txt'
                local f = assert(io.open(path(from), 'wb')); f:write('x'); f:close()

                local renamed = os.rename(path(from), path(to))
                local listed = FileSystem.GetFiles(base)[1]
                local removed = os.remove(path(to))
                local again, msg = os.remove(path(to))
                local remaining = #FileSystem.GetFiles(base)
                FileSystem.RemoveDirectory(base)
                return tostring(renamed) .. '|' .. tostring(listed) .. '|' .. tostring(removed) .. '|' .. tostring(again)
                    .. '|msgHasName=' .. tostring(type(msg) == 'string' and msg:find(to, 1, true) ~= nil) .. '|' .. remaining
            ");
            r.String.ShouldBe("true|efter_€_😀.txt|true|nil|msgHasName=true|0");
        }

        [Fact]
        public async Task LoadfileDofile_NonAsciiPath_LoadsScripts()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(NonAsciiPathSetup + @"
                local good = 'skript_\xc3\xa5\xe6\xb5\x8b.lua'
                local bad = 'fel_\xc3\xa9.lua'
                -- A UTF-8 BOM and a '#!' line are skipped, as by the stock loader.
                local f = assert(io.open(path(good), 'wb'))
                f:write('\xef\xbb\xbf#!/usr/bin/env lua\nreturn ... or \'dofile\', \'\xc3\xb6\'\n')
                f:close()
                f = assert(io.open(path(bad), 'wb')); f:write('return +'); f:close()

                local chunk = assert(loadfile(path(good)))
                local a, b = chunk('loadfile')
                local c = dofile(path(good))
                local failed, err = loadfile(path(bad))
                local missing, err2 = loadfile(path('saknas_\xe6\xb5\x8b.lua'))
                cleanup(good, bad)
                return tostring(a) .. '|' .. tostring(b) .. '|' .. tostring(c) .. '|' .. tostring(failed)
                    .. '|errHasBad=' .. tostring(type(err) == 'string' and err:find(bad, 1, true) ~= nil)
                    .. '|' .. tostring(missing)
                    .. '|err2HasName=' .. tostring(type(err2) == 'string' and err2:find('saknas_\xe6\xb5\x8b.lua', 1, true) ~= nil)
            ");
            r.String.ShouldBe("loadfile|ö|dofile|nil|errHasBad=true|nil|err2HasName=true");
        }

        [Fact]
        public async Task Require_NonAsciiPackagePathAndModuleName()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(NonAsciiPathSetup + @"
                local file = 'kitsune_m\xc3\xb6d_\xe6\xb5\x8b.lua'
                local f = assert(io.open(path(file), 'wb'))
                f:write('return { name = \'m\xc3\xb6d\' }')
                f:close()

                local savedPath = package.path
                package.path = path('?.lua')
                local found = package.searchpath('kitsune_m\xc3\xb6d_\xe6\xb5\x8b', package.path)
                local ok, mod = pcall(require, 'kitsune_m\xc3\xb6d_\xe6\xb5\x8b')
                package.path = savedPath
                package.loaded['kitsune_m\xc3\xb6d_\xe6\xb5\x8b'] = nil

                cleanup(file)
                return 'found==path=' .. tostring(found == path(file)) .. '|' .. tostring(ok) .. '|'
                    .. tostring(type(mod) == 'table' and mod.name or mod)
            ");
            r.String.ShouldBe("found==path=true|true|möd");
        }

        [Fact]
        public async Task Require_CSearchers_FindNonAsciiLibraryFiles()
        {
            using KitsuneEngine engine = new();

            // The files are not real libraries, so loading them fails, but only after the C
            // searcher (module file) and the C-root searcher ('root.sub' -> root library) have
            // found them at their non-ASCII paths: the error names the file it tried to load.
            LuaValue r = await engine.ExecuteStringAsync(NonAsciiPathSetup + @"
                local ext = sep == '\\' and '.dll' or '.so'
                local modFile = 'trasig_m\xc3\xb6d' .. ext
                local rootFile = 'r\xc3\xb6t_\xe6\xb5\x8b' .. ext
                for _, n in ipairs({ modFile, rootFile }) do
                    local f = assert(io.open(path(n), 'wb')); f:write('not a library'); f:close()
                end

                local savedPath, savedCPath = package.path, package.cpath
                package.path = ''
                package.cpath = path('?' .. ext)
                local ok1, e1 = pcall(require, 'trasig_m\xc3\xb6d')
                local ok2, e2 = pcall(require, 'r\xc3\xb6t_\xe6\xb5\x8b.under')
                local ok3, e3 = pcall(require, 'saknas_\xc3\xa9')
                package.path, package.cpath = savedPath, savedCPath

                cleanup(modFile, rootFile)
                local function has(s, part) return tostring(type(s) == 'string' and s:find(part, 1, true) ~= nil) end
                return tostring(ok1) .. '|' .. has(e1, 'error loading module') .. '|' .. has(e1, path(modFile))
                    .. '|' .. tostring(ok2) .. '|' .. has(e2, 'error loading module') .. '|' .. has(e2, path(rootFile))
                    .. '|' .. tostring(ok3) .. '|' .. has(e3, path('saknas_\xc3\xa9' .. ext))
                    .. '|' .. tostring(utf8.len(e1) ~= nil) .. '|' .. tostring(utf8.len(e2) ~= nil)
            ");
            r.String.ShouldBe("false|true|true|false|true|true|false|true|true|true");
        }

        [WindowsOnlyFact]
        public async Task PackagePath_FromLuaPathEnvironment_UsesUtf8AndDefault()
        {
            // package.path is rebuilt from LUA_PATH_5_5 read as UTF-8, with ';;' replaced by the
            // default path ('!' expanded to the executable's directory). The variable is set with
            // the engine's setenv (the C runtime's copy of the environment, which getenv reads)
            // and removed again afterwards. (Windows only: on Linux setenv(name, '') leaves an
            // empty variable, which would give later engines an empty package.path.)
            string dir = Path.Combine(Path.GetTempPath(), "kitsune_lpath_ö测_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "kitsune_envmöd.lua"), "return 'från env'");
            string luaPath = dir + "\\?.lua;;";
            string? previous = null;
            try
            {
                using (KitsuneEngine setup = new())
                {
                    previous = (await setup.ExecuteStringAsync("return os.getenv('LUA_PATH_5_5')")).String;
                    setup.SetVariable("luaPath", (LuaValue)luaPath);
                    await setup.ExecuteStringAsync("setenv('LUA_PATH_5_5', luaPath, true)");
                }

                using KitsuneEngine engine = new();
                engine.SetVariable("prefix", (LuaValue)(dir + "\\?.lua;"));
                LuaValue r = await engine.ExecuteStringAsync(@"
                    local p = package.path
                    local ok, mod = pcall(require, 'kitsune_envm\xc3\xb6d')
                    package.loaded['kitsune_envm\xc3\xb6d'] = nil
                    return 'prefix=' .. tostring(p:sub(1, #prefix) == prefix) .. '|longer=' .. tostring(#p > #prefix)
                        .. '|noDoubleSemicolon=' .. tostring(not p:find(';;', 1, true))
                        .. '|noBang=' .. tostring(not p:find('!', 1, true))
                        .. '|' .. tostring(ok) .. '|' .. tostring(mod)
                ");
                r.String.ShouldBe("prefix=true|longer=true|noDoubleSemicolon=true|noBang=true|true|från env");
            }
            finally
            {
                // An empty value removes the variable on Windows, restoring "not set".
                using (KitsuneEngine restore = new())
                {
                    restore.SetVariable("previous", (LuaValue)(previous ?? string.Empty));
                    await restore.ExecuteStringAsync("setenv('LUA_PATH_5_5', previous, true)");
                }

                Directory.Delete(dir, true);
            }
        }

        [Fact]
        public async Task OsGetenv_NonAsciiValue_RoundTrips()
        {
            using KitsuneEngine engine = new();

            // The long value makes os.getenv grow its per-thread buffer; the short one read
            // afterwards must not be affected by what was left in it.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local long = string.rep('\xc3\xbc\xe6\xb5\x8b', 2000) .. '\xf0\x9f\x98\x80'
                setenv('KITSUNE_OSGETENV_LONG', long, true)
                setenv('KITSUNE_OSGETENV_SHORT', 'v\xc3\xa4rde \xe2\x82\xac', true)
                local a = os.getenv('KITSUNE_OSGETENV_LONG')
                local b = os.getenv('KITSUNE_OSGETENV_SHORT')
                return 'long==a=' .. tostring(a == long) .. '|' .. tostring(b) .. '|' .. tostring(os.getenv('KITSUNE_OSGETENV_NOT_SET_\xc3\xa9'))
            ");
            r.String.ShouldBe("long==a=true|värde €|nil");
        }

        [Fact]
        public async Task OsTmpname_ReturnsUsablePath()
        {
            // Smoke test in the default temp directory. A non-ASCII temp folder can't be tested
            // in-process: the CRT's tmpnam reads the temp directory once, on its first call, and
            // ignores later TMP changes, so the result would depend on test order.
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local name = os.tmpname()
                local f = assert(io.open(name, 'wb'))
                f:write('tmp')
                f:close()
                local removed = os.remove(name)
                return type(name) .. '|validUtf8=' .. tostring(utf8.len(name) ~= nil) .. '|' .. tostring(removed)
            ");
            r.String.ShouldBe("string|validUtf8=true|true");
        }

        [Fact]
        public async Task IoPopenOsExecute_NoWindowCases()
        {
            using KitsuneEngine engine = new();

            // The parts of io.popen / os.execute that start no process (and so open no console
            // window), for runs where the annoying round-trip test below is skipped:
            // os.execute() only reports whether a shell exists, and an invalid popen mode is an
            // argument error before anything is started.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local hasShell = os.execute()
                local ok1, e1 = pcall(io.popen, 'x', 'q')
                local ok2 = pcall(io.popen, 'x', 'r+')
                local ok3 = pcall(io.popen, 'x', 'a')
                return tostring(hasShell) .. '|' .. tostring(ok1) .. '|e1InvalidMode='
                    .. tostring(type(e1) == 'string' and e1:find('invalid mode', 1, true) ~= nil)
                    .. '|' .. tostring(ok2) .. '|' .. tostring(ok3)
            ");
            r.String.ShouldBe("true|false|e1InvalidMode=true|false|false");
        }

        [AnnoyingFact]
        public async Task IoPopenOsExecute_NonAsciiPathInCommand()
        {
            using KitsuneEngine engine = new();

            // The command line itself carries the non-ASCII path; the file content is ASCII so
            // the child's output code page does not matter.
            LuaValue r = await engine.ExecuteStringAsync(NonAsciiPathSetup + @"
                local windows = sep == '\\'
                local name = 'kommando_\xc3\xa5\xe6\xb5\x8b.txt'
                local f = assert(io.open(path(name), 'wb')); f:write('piped'); f:close()

                local p = assert(io.popen((windows and 'type ""%s""' or 'cat ""%s""'):format(path(name))))
                local out = p:read('a')
                p:close()

                local created = 'skapad_\xe2\x82\xac.txt'
                local ok = os.execute((windows and 'type nul > ""%s""' or ': > ""%s""'):format(path(created)))
                local exists = FileSystem.GetFileInfo(path(created)) ~= nil

                cleanup(name, created)
                return tostring(out) .. '|' .. tostring(ok) .. '|' .. tostring(exists)
            ");
            r.String.ShouldBe("piped|true|true");
        }

        [WindowsOnlyFact]
        public async Task PackageLoadlib_NonAsciiPath_LoadsLibrary()
        {
            // Any DLL will do for loadlib(path, '*'), which only loads it. The copy is deleted
            // after the engine is disposed, since lua_close is what unloads it.
            string dir = Path.Combine(Path.GetTempPath(), "kitsune_lib_ö测_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            string dll = Path.Combine(dir, "vérsion_€.dll");
            File.Copy(Path.Combine(Environment.SystemDirectory, "version.dll"), dll);
            try
            {
                using (KitsuneEngine engine = new())
                {
                    engine.SetVariable("dllPath", (LuaValue)dll);
                    LuaValue r = await engine.ExecuteStringAsync(@"
                        local ok = package.loadlib(dllPath, '*')
                        -- A real export resolves to a function (not called: it isn't a lua_CFunction).
                        local fn = package.loadlib(dllPath, 'GetFileVersionInfoSizeW')
                        local noSym, err1, where1 = package.loadlib(dllPath, 'kitsune_no_such_symbol')
                        local missing, err2, where2 = package.loadlib(dllPath .. '.saknas', '*')
                        return tostring(ok) .. '|' .. type(fn) .. '|' .. tostring(noSym) .. '|' .. type(err1) .. '|' .. tostring(where1)
                            .. '|' .. tostring(missing) .. '|' .. type(err2) .. '|' .. tostring(where2)
                            .. '|' .. tostring(utf8.len(err1) ~= nil) .. '|' .. tostring(utf8.len(err2) ~= nil)
                    ");
                    r.String.ShouldBe("true|function|nil|string|init|nil|string|open|true|true");
                }
            }
            finally
            {
                try
                {
                    Directory.Delete(dir, true);
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }

        [WindowsOnlyFact]
        public async Task FileSystem_LongNonAsciiPath_IsNotRejectedAsTooLong()
        {
            using KitsuneEngine engine = new();

            // 400 CJK characters are 1200 UTF-8 bytes but only 400 UTF-16 units, well within
            // the 1023-unit limit; the lookup itself just finds nothing. A path that really is
            // too long still raises.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local sep = package.config:sub(1,1)
                local base = os.getenv('TEMP') or '.'
                local okLong, info = pcall(FileSystem.GetFileInfo, base .. sep .. string.rep('\xe6\xb5\x8b', 400))
                local okHuge, err = pcall(FileSystem.GetFileInfo, base .. sep .. string.rep('\xe6\xb5\x8b', 1100))
                return tostring(okLong) .. '|' .. tostring(info) .. '|' .. tostring(okHuge) .. '|errTooLong='
                    .. tostring(type(err) == 'string' and err:find('too long', 1, true) ~= nil)
            ");
            r.String.ShouldBe("true|nil|false|errTooLong=true");
        }

        [Fact]
        public async Task FileSystem_GetDirectories_ReturnsOnlyDirs()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local sep = package.config:sub(1,1)
                local base = FileSystem.GetTempFileName() .. '_kitsune_dirs'
                FileSystem.CreateDirectory(base)
                FileSystem.CreateDirectory(base .. sep .. 'sub1')
                FileSystem.CreateDirectory(base .. sep .. 'sub2')
                local f = FileSystem.Open(base .. sep .. 'file.txt', 'wb'); f:write('f'); f:close()
                local dirs = FileSystem.GetDirectories(base)
                FileSystem.Delete(base .. sep .. 'file.txt')
                FileSystem.RemoveDirectory(base .. sep .. 'sub1')
                FileSystem.RemoveDirectory(base .. sep .. 'sub2')
                FileSystem.RemoveDirectory(base)
                return tostring(#dirs == 2)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task FileSystem_GetAll_ReturnsMixedEntries()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local sep = package.config:sub(1,1)
                local base = FileSystem.GetTempFileName() .. '_kitsune_all'
                FileSystem.CreateDirectory(base)
                FileSystem.CreateDirectory(base .. sep .. 'subdir')
                local f = FileSystem.Open(base .. sep .. 'file.txt', 'wb'); f:write('f'); f:close()
                local all = FileSystem.GetAll(base)
                FileSystem.Delete(base .. sep .. 'file.txt')
                FileSystem.RemoveDirectory(base .. sep .. 'subdir')
                FileSystem.RemoveDirectory(base)
                return tostring(#all == 2)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task FileSystem_GetAll_EntriesHaveExpectedFields()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local sep = package.config:sub(1,1)
                local base = FileSystem.GetTempFileName() .. '_kitsune_fields'
                FileSystem.CreateDirectory(base)
                local f = FileSystem.Open(base .. sep .. 'f.txt', 'wb'); f:write('abc'); f:close()
                local all = FileSystem.GetAll(base)
                local entry = all[1]
                FileSystem.Delete(base .. sep .. 'f.txt')
                FileSystem.RemoveDirectory(base)
                return tostring(entry ~= nil) .. '|' .. type(entry.FileName) .. '|' .. type(entry.isFolder) .. '|'
                    .. tostring(entry.isLink) .. '|' .. tostring(entry.isPlaceholder) .. '|' .. type(entry.Size)
            ");
            r.String.ShouldBe("true|string|boolean|false|false|number");
        }

        [WindowsFact]
        public async Task FileSystem_OfflineFile_IsPlaceholder()
        {
            // Cloud recall attributes can only be set by a sync provider, but OFFLINE is settable
            // and takes the same path.
            string dir = Path.Combine(Path.GetTempPath(), "_kitsune_placeholder_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            string file = Path.Combine(dir, "off.txt");
            File.WriteAllText(file, "abc");
            File.SetAttributes(file, FileAttributes.Offline);
            try
            {
                using KitsuneEngine engine = new();
                LuaValue r = await engine.ExecuteStringAsync(@"
                    local all = FileSystem.GetAll([[" + dir + @"]])
                    local info = FileSystem.GetFileInfo([[" + file + @"]])
                    return tostring(all[1].isPlaceholder) .. '|' .. tostring(info.isPlaceholder) .. '|' .. tostring(info.isLink)
                ");
                r.String.ShouldBe("true|true|false");
            }
            finally
            {
                File.SetAttributes(file, FileAttributes.Normal);
                Directory.Delete(dir, true);
            }
        }

        [WindowsFact]
        public async Task FileSystem_Junction_IsLinkWithTarget()
        {
            string dir = NewLinkTestDir();
            string target = Path.Combine(dir, "target");
            try
            {
                // Junctions need no privilege, unlike symlinks.
                using (var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                    "cmd.exe", $"/c mklink /J \"{Path.Combine(dir, "junc")}\" \"{target}\"")
                    { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!)
                {
                    p.WaitForExit();
                    p.ExitCode.ShouldBe(0);
                }

                using KitsuneEngine engine = new();
                LuaValue r = await engine.ExecuteStringAsync(DescribeLinks(dir));
                r.String.ShouldBe(string.Join("\n",
                    $"all:junc|true|junction|{target}|true",
                    "all:target|false|nil|nil|false",
                    $"info:junc|true|junction|{target}|true",
                    "info:target|false|nil|nil|false"));
            }
            finally
            {
                // A recursive delete is refused on the junction itself, so remove the link first.
                if (Directory.Exists(Path.Combine(dir, "junc")))
                {
                    Directory.Delete(Path.Combine(dir, "junc"));
                }

                Directory.Delete(Path.GetDirectoryName(dir)!, true);
            }
        }

        [SkippableFact]
        public async Task FileSystem_Symlinks_AbsoluteAndRelativeTargets()
        {
            Skip.IfNot(OperatingSystem.IsWindows(), "Windows-only test");
            string dir = NewLinkTestDir();
            string target = Path.Combine(dir, "target");
            try
            {
                try
                {
                    Directory.CreateSymbolicLink(Path.Combine(dir, "abs"), target);
                    Directory.CreateSymbolicLink(Path.Combine(dir, "rel"), "target");
                    File.CreateSymbolicLink(Path.Combine(dir, "file"), "target\\x.txt");
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    Skip.If(true, "Creating symlinks needs Developer Mode or elevation");
                }

                using KitsuneEngine engine = new();
                LuaValue r = await engine.ExecuteStringAsync(DescribeLinks(dir));
                r.String.ShouldBe(string.Join("\n",
                    $"all:abs|true|symlink|{target}|true",
                    "all:file|true|symlink|target\\x.txt|true",
                    "all:rel|true|symlink|target|true",
                    "all:target|false|nil|nil|false",
                    $"info:abs|true|symlink|{target}|true",
                    "info:file|true|symlink|target\\x.txt|true",
                    "info:rel|true|symlink|target|true",
                    "info:target|false|nil|nil|false"));
            }
            finally
            {
                Directory.Delete(Path.GetDirectoryName(dir)!, true);
            }
        }

        [Fact]
        public async Task FileSystem_SetCurrentDirectory_ChangesDirectory()
        {
            // The current directory is process-wide; restore it even if the script fails.
            string original = Directory.GetCurrentDirectory();
            using KitsuneEngine engine = new();
            try
            {
                LuaValue r = await engine.ExecuteStringAsync(@"
                local orig = FileSystem.CurrentDirectory()
                local tmp  = FileSystem.GetTempFileName() .. '_kitsune_chdir'
                FileSystem.CreateDirectory(tmp)
                local ok = FileSystem.SetCurrentDirectory(tmp)
                local now = FileSystem.CurrentDirectory()
                FileSystem.SetCurrentDirectory(orig)
                FileSystem.RemoveDirectory(tmp)
                return tostring(ok == true) .. '|' .. tostring(now == tmp) .. '|' .. tostring(FileSystem.CurrentDirectory() == orig)
            ");
                r.String.ShouldBe("true|true|true");
            }
            finally
            {
                Directory.SetCurrentDirectory(original);
            }
        }

        // CSV instance extras
        [Fact]
        public async Task CSV_Tostring_FixedDelimiterInstance()
        {
            using KitsuneEngine engine = new();

            // __tostring on a fixed-delimiter instance reports the character.
            LuaValue r = await engine.ExecuteStringAsync("return tostring(CSV.New(';'))");
            r.String.ShouldBe("CSV(';')");
        }

        [Fact]
        public async Task CSV_New_CalledOnInstance_CreatesNewIndependentInstance()
        {
            using KitsuneEngine engine = new();

            // csv:New(delim) must ignore the existing instance and return a fresh one
            // with its own delimiter — not a reference to the original.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local a = CSV.New(';')
                local b = a:New(',')
                -- Decode the same input with both: 'a' splits on ';', 'b' does not.
                local ta = a:Decode('x;y;z')
                local tb = b:Decode('x;y;z')
                return #ta.Rows[1] .. '|' .. tostring(ta.Rows[1][2]) .. '|' .. #tb.Rows[1]
            ");
            r.String.ShouldBe("3|y|1");
        }

        [Fact]
        public async Task CSV_InstanceReuse_MultipleDecodeCalls_BothCorrect()
        {
            using KitsuneEngine engine = new();

            // The same instance must produce correct results across successive Decode calls.
            // DecodeCsvWith resets pos/last/len but preserves the buffer allocation.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local csv = CSV.New()
                local t1 = csv:Decode('a,b,c')
                local t2 = csv:Decode('1,2,3')
                return tostring(t1.Rows[1][1]) .. '|' .. tostring(t1.Rows[1][3]) .. '|'
                    .. tostring(t2.Rows[1][1]) .. '|' .. tostring(t2.Rows[1][3])
            ");
            r.String.ShouldBe("a|c|1|3");
        }

        [Fact]
        public async Task CSV_AutoDetect_ReSniffsDelimiterOnEachDecode()
        {
            using KitsuneEngine engine = new();

            // An auto-detect instance must sniff fresh on every Decode call;
            // the sniffed delimiter from call 1 must not bleed into call 2.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local csv = CSV.New()
                local t1 = csv:Decode('a,b,c')   -- sniffs comma
                local t2 = csv:Decode('x;y;z')   -- must sniff semicolon, not reuse comma
                return tostring(t1.Rows[1][2]) .. '|' .. tostring(t2.Rows[1][2])
            ");
            r.String.ShouldBe("b|y");
        }

        [Fact]
        public async Task CSV_DecodeFromFunction_NonReadableStream_RaisesError()
        {
            using KitsuneEngine engine = new();

            // Passing a write-only stream must produce a clean Lua error, not a crash.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local OPEN, CLOSE, CAP_WRITE = 0, 1, 2
                local s = Stream.New(function(op)
                    if op == OPEN  then return CAP_WRITE end
                    if op == CLOSE then return true end
                end)
                local ok, err = pcall(function()
                    CSV.New():DecodeFromFunction(s)
                end)
                return tostring(ok) .. '|' .. type(err)
            ");
            r.String.ShouldBe("false|string");
        }

        [Fact]
        public async Task CSV_InstanceReuse_EncodeAfterDecode_BothCorrect()
        {
            using KitsuneEngine engine = new();

            // Encode after Decode on the same instance must work; the buffer fields
            // used by Decode do not interfere with LuaL_Buffer used by Encode.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local csv = CSV.New(';')
                local t   = csv:Decode('a;b;c')
                local enc = csv:Encode({{tostring(t.Rows[1][1]), tostring(t.Rows[1][3])}})
                return enc
            ");
            r.String.ShouldBe("a;c");
        }

        [Fact]
        public async Task CSV_DecodeFromFunction_InstanceAutoDetectDoesNotBleedIntoSecondIterator()
        {
            using KitsuneEngine engine = new();

            // Two separate DecodeFromFunction iterators created from the same auto-detect
            // instance must each detect their own delimiter independently.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local csv = CSV.New()
                local rows1 = {}
                local done1 = false
                for row in csv:DecodeFromFunction(function()
                    if done1 then return nil end
                    done1 = true
                    return 'a,b'
                end) do
                    table.insert(rows1, tostring(row[2]))
                end
                local rows2 = {}
                local done2 = false
                for row in csv:DecodeFromFunction(function()
                    if done2 then return nil end
                    done2 = true
                    return 'x;y'
                end) do
                    table.insert(rows2, tostring(row[2]))
                end
                return rows1[1] .. '|' .. rows2[1]
            ");
            r.String.ShouldBe("b|y");
        }

        // Json extras
        [Fact]
        public async Task Json_NegativeInfinity_EncodesAsSpecialLiteral()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return Json.New():Encode(-math.huge)");
            r.String.ShouldBe("-1e+9999");
        }

        [Fact]
        public async Task Json_Tostring_ReturnsNonEmptyString()
        {
            using KitsuneEngine engine = new();

            // __tostring on a Json instance returns "Json: <pointer>".
            LuaValue r = await engine.ExecuteStringAsync("return tostring(Json.New())");
            r.String.ShouldStartWith("Json: ");
            r.String.Length.ShouldBeGreaterThan("Json: ".Length);
        }

        [Fact]
        public async Task Json_Dispose_CanBeCalledExplicitly()
        {
            using KitsuneEngine engine = new();

            // Json.Dispose() only frees the output buffer: it is idempotent and the instance stays usable.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local j = Json.New(false)
                local first = j:Dispose()
                local second = j:Dispose()
                return tostring(first) .. '|' .. tostring(second) .. '|' .. j:Encode({a = 1})
            ");
            r.String.ShouldBe("nil|nil|{\"a\":1}");
        }

        // Regression: Dispose (also the __gc handler) freed the buffers but kept their sizes,
        // so using the instance again wrote into freed memory, and MsgPack's buffer was freed
        // twice when __gc ran after an explicit Dispose. Encode first so there is a buffer to free.
        [Theory]
        [InlineData("Json", "{a = 1}", "a")]
        [InlineData("Yaml", "{a = 1}", "a")]
        [InlineData("Toml", "{a = 1}", "a")]
        [InlineData("MsgPack", "{a = 1}", "a")]
        [InlineData("Ini", "{s = {a = 1}}", "s.a")]
        public async Task Encoder_UsedAfterDisposeAndCollected_StaysUsable(string module, string value, string field)
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync($@"
                local x = {module}.New()
                x:Encode({value})
                x:Dispose()
                local decoded = x:Decode(x:Encode({value}))
                x = nil
                collectgarbage()
                collectgarbage()
                return tostring(decoded.{field})
            ");
            r.String.ShouldBe("1");
        }

        // Regression: decode errors printed a literal "%zu"; Lua's own formatter has no %zu.
        [Fact]
        public async Task Json_DecodeError_ReportsLineNumber()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local ok, err = pcall(function() return Json.New():Decode('{""a"":1,\n""b"" 2}') end)
                return tostring(ok) .. '|' .. tostring(err)
            ");
            r.String!.ShouldStartWith("false|");
            r.String!.ShouldContain("at line 2");
            r.String!.ShouldNotContain("%");
        }

        [Fact]
        public async Task Xml_UsedAfterDisposeAndCollected_StaysUsable()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local x = Xml.New()
                x:Decode('<a>1</a>')
                x:Dispose()
                local decoded = x:Decode('<a>1</a>')
                x = nil
                collectgarbage()
                collectgarbage()
                return type(decoded)
            ");
            r.String.ShouldBe("table");
        }

        [Fact]
        public async Task Json_Decode_ChunkedFunction_ParsesValues()
        {
            using KitsuneEngine engine = new();

            // json:Decode(fn) calls fn() repeatedly to get input chunks; returning
            // nil or "" signals end of input.  Tests the chunkFnIdx code path.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local j      = Json.New()
                local chunks = { '[1,', '2,', '3]' }
                local i      = 0
                local t = j:Decode(function()
                    i = i + 1
                    return chunks[i]
                end)
                return type(t) .. '|' .. tostring(t[1]) .. '|' .. tostring(t[2]) .. '|' .. tostring(t[3])
            ");
            r.String.ShouldBe("table|1|2|3");
        }

        [Fact]
        public async Task Json_Decode_ChunkedFunction_MultipleValues()
        {
            using KitsuneEngine engine = new();

            // Each Decode(fn) call drains exactly one JSON value; the fn is fresh
            // each call so this tests that chunkFnIdx is properly reset.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local j   = Json.New()
                local src = '[1,2,3]'
                local pos = 1
                local v = j:Decode(function()
                    if pos > #src then return nil end
                    local chunk = src:sub(pos, pos + 1)
                    pos = pos + 2
                    return chunk
                end)
                return type(v) .. '|' .. tostring(v[1]) .. '|' .. tostring(v[3])
            ");
            r.String.ShouldBe("table|1|3");
        }

        // Json SetDecodeNull
        [Fact]
        public async Task SetDecodeNull_DefaultFalse_NullDecodesAsNil()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local json = Json.New()
                local t = json:Decode('{""value"":null}')
                return tostring(t.value == nil)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task SetDecodeNull_DefaultFalse_NullIsFalsy_CoalescingWorks()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local json = Json.New()
                local t = json:Decode('{""value"":null}')
                local result = t.value and 'truthy' or 'falsy'
                return result
            ");
            r.String.ShouldBe("falsy");
        }

        [Fact]
        public async Task SetDecodeNull_DefaultFalse_RoundTripIsLossy()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local json = Json.New()
                local t = json:Decode('{""value"":null}')
                return json:Encode(t)
            ");

            // nil key is omitted — the table is now empty, encodes as []
            r.String.ShouldBe("[]");
        }

        [Fact]
        public async Task SetDecodeNull_True_NullDecodesAsJsonNull()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local json = Json.New()
                json:SetDecodeNull(true)
                local t = json:Decode('{""value"":null}')
                return tostring(t.value == Json.Null)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task SetDecodeNull_True_RoundTripPreservesNull()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local json = Json.New(false)
                json:SetDecodeNull(true)
                local t = json:Decode('{""value"":null}')
                return json:Encode(t)
            ");
            r.String.ShouldBe("{\"value\":null}");
        }

        [Fact]
        public async Task SetDecodeNull_ReturnsSelf_AllowsChaining()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local json = Json.New():SetDecodeNull(true)
                local t = json:Decode('{""x"":null}')
                return tostring(t.x == Json.Null)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task SetDecodeNull_False_AfterTrue_RestoresNil()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local json = Json.New()
                json:SetDecodeNull(true)
                json:SetDecodeNull(false)
                local t = json:Decode('{""value"":null}')
                return tostring(t.value == nil)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task SetDecodeNull_True_NonNullValuesUnaffected()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local json = Json.New()
                json:SetDecodeNull(true)
                local t = json:Decode('{""a"":1,""b"":""hello"",""c"":true,""d"":null}')
                return tostring(t.a) .. ',' .. t.b .. ',' .. tostring(t.c) .. ',' .. tostring(t.d == Json.Null)
            ");
            r.String.ShouldBe("1,hello,true,true");
        }

        [Fact]
        public async Task SetDecodeNull_DefaultFalse_NullInArray_BecomesNil()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local json = Json.New()
                local t = json:Decode('[1,null,3]')
                return tostring(t[1]) .. ',' .. tostring(t[2]) .. ',' .. tostring(t[3])
            ");
            r.String.ShouldBe("1,nil,3");
        }

        // SetEncodeEmptyObject
        [Fact]
        public async Task SetEncodeEmptyObject_DefaultFalse_EmptyTableEncodesAsArray()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local json = Json.New()
                return json:Encode({})
            ");
            r.String.ShouldBe("[]");
        }

        [Fact]
        public async Task SetEncodeEmptyObject_True_EmptyTableEncodesAsObject()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local json = Json.New()
                json:SetEncodeEmptyObject(true)
                return json:Encode({})
            ");
            r.String.ShouldBe("{}");
        }

        [Fact]
        public async Task SetEncodeEmptyObject_True_NonEmptyTableUnaffected()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local json = Json.New(false)
                json:SetEncodeEmptyObject(true)
                return json:Encode({1, 2, 3})
            ");
            r.String.ShouldBe("[1,2,3]");
        }

        [Fact]
        public async Task SetEncodeEmptyObject_True_EmptyObjectSentinelEncodesAsObject()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local json = Json.New()
                json:SetEncodeEmptyObject(true)
                return json:Encode(Json.EmptyObject)
            ");
            r.String.ShouldBe("{}");
        }

        [Fact]
        public async Task SetEncodeEmptyObject_EmptyObject_IsDistinctFromNull()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                return tostring(Json.EmptyObject ~= Json.Null)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task SetEncodeEmptyObject_EmptyObject_SameReferenceEveryTime()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                return tostring(Json.EmptyObject == Json.EmptyObject)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task SetEncodeEmptyObject_True_DecodeEmptyObjectReturnsSentinel()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local json = Json.New()
                json:SetEncodeEmptyObject(true)
                local v = json:Decode('{}')
                return tostring(v == Json.EmptyObject)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task SetEncodeEmptyObject_False_DecodeEmptyObjectReturnsTable()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local json = Json.New()
                local v = json:Decode('{}')
                return tostring(type(v) == 'table')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task SetEncodeEmptyObject_True_RoundTrips()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local json = Json.New()
                json:SetEncodeEmptyObject(true)
                local encoded = json:Encode({})
                local decoded = json:Decode(encoded)
                return 'decoded==sentinel=' .. tostring(decoded == Json.EmptyObject) .. '|' .. encoded
            ");
            r.String.ShouldBe("decoded==sentinel=true|{}");
        }

        [Fact]
        public async Task SetEncodeEmptyObject_True_SentinelInTable_EncodesAsObject()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local json = Json.New(false)
                json:SetEncodeEmptyObject(true)
                return json:Encode({empty = Json.EmptyObject})
            ");
            r.String.ShouldBe("{\"empty\":{}}");
        }

        [Fact]
        public async Task SetEncodeEmptyObject_ReturnsSelf_AllowsChaining()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local json = Json.New():SetEncodeEmptyObject(true)
                return json:Encode({})
            ");
            r.String.ShouldBe("{}");
        }

        [Fact]
        public async Task SetEncodeEmptyObject_False_AfterTrue_RestoresArray()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local json = Json.New()
                json:SetEncodeEmptyObject(true)
                json:SetEncodeEmptyObject(false)
                return json:Encode({})
            ");
            r.String.ShouldBe("[]");
        }

        // Stream extras
        // Stream.Id
        [Fact]
        public async Task Stream_Id_ReturnsInteger()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New()
                return tostring(math.type(s:Id()) == 'integer')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Stream_Id_SameStream_ReturnsSameValue()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New()
                return tostring(s:Id() == s:Id())
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Stream_Id_DifferentStreams_ReturnDifferentValues()
        {
            using KitsuneEngine engine = new();

            // Write to both so their internal buffers are allocated, making ids meaningful.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local a = Stream.New()
                a:Write('x')
                local b = Stream.New()
                b:Write('x')
                return tostring(a:Id() ~= b:Id())
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Stream_Id_TwoLiveMemoryStreams_Differ()
        {
            using KitsuneEngine engine = new();

            // Id falls back to the native pointer, so it is only unique among live streams:
            // a stream created after another was collected may reuse its id.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local a = Stream.New('hello')
                local b = Stream.New('hello')
                local id1, id2 = a:Id(), b:Id()
                return tostring(math.type(id1)) .. '|' .. tostring(math.type(id2)) .. '|' .. tostring(id1 ~= id2)
            ");
            r.String.ShouldBe("integer|integer|true");
        }

        [Fact]
        public async Task Stream_Id_FileStream_IsStable()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local path = FileSystem.GetTempFileName() .. '_kitsune_id_test.bin'
                local w = Stream.Open(path, 'wb')
                w:Write('x')
                local id1 = w:Id()
                local id2 = w:Id()
                w:Close()
                os.remove(path)
                return tostring(id1 == id2) .. '|' .. tostring(math.type(id1))
            ");
            r.String.ShouldBe("true|integer");
        }

        [Fact]
        public async Task Stream_Id_LuaFnBackend_IsNonZero()
        {
            using KitsuneEngine engine = new();

            // Lua fn backends have no vtbl->getid; the fallback is the LuaStream*
            // userdata pointer itself, which must be non-zero.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New(function(op) if op == 0 then return 1 end if op == 1 then return true end end)
                return tostring(s:Id() ~= 0) .. '|' .. tostring(math.type(s:Id()))
            ");
            r.String.ShouldBe("true|integer");
        }

        [Fact]
        public async Task Stream_Id_LuaFnBackend_SameInstanceSameId()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New(function(op) if op == 0 then return 1 end if op == 1 then return true end end)
                return tostring(s:Id() == s:Id())
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Stream_WriteDouble_ReadDouble_RoundTrip()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New()
                s:WriteDouble(3.141592653589793)
                s:Seek(0)
                local v = s:ReadDouble()
                return tostring(math.abs(v - 3.141592653589793) < 1e-12)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Stream_UnsignedNumericTypes_RoundTrip()
        {
            using KitsuneEngine engine = new();

            // WriteUnsignedShort / WriteUnsignedInt / WriteUnsignedLong — each must
            // round-trip without sign-extension or truncation.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New()
                s:WriteUnsignedShort(60000)
                s:WriteUnsignedInt(3000000000)
                s:WriteUnsignedLong(9000000000)
                s:Seek(0)
                return tostring(s:ReadUnsignedShort()) .. ':'
                    .. tostring(s:ReadUnsignedInt()) .. ':'
                    .. tostring(s:ReadUnsignedLong())
            ");
            r.String.ShouldBe("60000:3000000000:9000000000");
        }

        [Fact]
        public async Task Stream_WriteUtf8_WriteAndReadBack()
        {
            using KitsuneEngine engine = new();

            // WriteUtf8 converts Latin-1 bytes to UTF-8; the raw bytes can be
            // Read back as a regular Lua string.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New()
                s:WriteUtf8('hello')
                s:Seek(0)
                return s:Read()
            ");
            r.String.ShouldBe("hello");
        }

        [Fact]
        public async Task Stream_WriteUtf8_EmbeddedNullByte_WritesFullString()
        {
            using KitsuneEngine engine = new();

            // An embedded '\0' must not stop the conversion: the length from
            // luaL_checklstring is used so all bytes are encoded and written.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New()
                s:WriteUtf8('a\0b')   -- 3 bytes: 'a', null, 'b'
                local _, info = s:GetInfo()
                return tostring(info.len == 3)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Stream_ReadUtf8_ReturnsBytesAndCodepoint()
        {
            using KitsuneEngine engine = new();

            // ReadUtf8 reads exactly one UTF-8 codepoint and returns
            // (raw_bytes_string, codepoint_integer).
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New()
                s:Write('A')           -- single ASCII codepoint (U+0041)
                s:Seek(0)
                local bytes, cp = s:ReadUtf8()
                return tostring(bytes) .. '|' .. tostring(cp)
            ");
            r.String.ShouldBe("A|65");
        }

        [Fact]
        public async Task Stream_SetByte_AtPosition_ModifiesWithoutMovingCursor()
        {
            using KitsuneEngine engine = new();

            // SetByte(value, pos) writes one byte at pos, restores cursor, then
            // a Read from the original position sees the patched byte.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New()
                s:Write('ABCD')
                s:SetByte(88, 1)   -- patch index 1 ('B') with 'X' (88)
                s:Seek(0)
                return s:Read()    -- should read 'AXCD'
            ");
            r.String.ShouldBe("AXCD");
        }

        [Fact]
        public async Task Stream_Tostring_ReadableAndSeekable_ReadsContent()
        {
            using KitsuneEngine engine = new();

            // __tostring reads and returns the stream content ONLY for in-memory
            // streams.  File streams and custom backends use the pointer fallback
            // to avoid side effects and large reads.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New('hello')
                s:Seek(0)
                return tostring(s)
            ");
            r.String.ShouldBe("hello");
        }

        [Fact]
        public async Task Stream_Tostring_FileStream_ReturnsFallbackString()
        {
            using KitsuneEngine engine = new();

            // A file stream opened with "rb" has CAP_READ + CAP_SEEK, but __tostring
            // must NOT silently read the file — it must return the pointer fallback.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local path = FileSystem.GetTempFileName() .. '_kitsune_tostring_test.bin'
                local w = Stream.Open(path, 'wb')
                w:Write('secret')
                w:Close()
                local r = Stream.Open(path, 'rb')
                local str = tostring(r)
                r:Close()
                os.remove(path)
                return type(str) .. '|len>0=' .. tostring(#str > 0) .. '|differsFromContent=' .. tostring(str ~= 'secret')
            ");
            r.String.ShouldBe("string|len>0=true|differsFromContent=true");
        }

        [Fact]
        public async Task Stream_Tostring_NonReadableStream_ReturnsFallbackString()
        {
            using KitsuneEngine engine = new();

            // A write-only stream lacks CAP_READ; __tostring must return a pointer
            // string rather than attempting to read the stream.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local OPEN, CLOSE, CAP_WRITE = 0, 1, 2
                local s = Stream.New(function(op)
                    if op == OPEN  then return CAP_WRITE end
                    if op == CLOSE then return true end
                end)
                local str = tostring(s)
                return type(str) .. '|len>0=' .. tostring(#str > 0) .. '|notEmpty=' .. tostring(str ~= '')
            ");
            r.String.ShouldBe("string|len>0=true|notEmpty=true");
        }

        [Fact]
        public async Task Stream_Tostring_ReadableButNotSeekable_ReturnsFallbackString()
        {
            using KitsuneEngine engine = new();

            // A read-only stream without CAP_SEEK must also fall back to the pointer
            // string — reading without being able to seek would silently consume data.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local OPEN, CLOSE, READ, CAP_READ = 0, 1, 2, 1
                local s = Stream.New(function(op, len)
                    if op == OPEN  then return CAP_READ end
                    if op == CLOSE then return true end
                    if op == READ  then return 'canary' end
                end)
                local str = tostring(s)
                -- must be a non-empty string that is NOT the backend's read data
                return type(str) .. '|len>0=' .. tostring(#str > 0) .. '|differsFromBackendData=' .. tostring(str ~= 'canary')
            ");
            r.String.ShouldBe("string|len>0=true|differsFromBackendData=true");
        }

        // Write / Read coverage
        [Fact]
        public async Task Stream_Write_ReturnsWrittenByteCount()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New()
                return tostring(s:Write('hello'))
            ");
            r.String.ShouldBe("5");
        }

        [Fact]
        public async Task Stream_Write_WithLimit_TruncatesOutput()
        {
            using KitsuneEngine engine = new();

            // Write(value, limit) writes at most 'limit' bytes.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New()
                s:Write('hello world', 5)
                s:Seek(0)
                return s:Read()
            ");
            r.String.ShouldBe("hello");
        }

        [Fact]
        public async Task Stream_Write_WithBoolean_WritesSingleByte()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New()
                s:Write(true)
                s:Write(false)
                s:Seek(0)
                return tostring(s:ReadByte()) .. ':' .. tostring(s:ReadByte())
            ");
            r.String.ShouldBe("1:0");
        }

        [Fact]
        public async Task Stream_Write_UnsupportedType_ReturnsZero()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New()
                return tostring(s:Write(nil))
            ");
            r.String.ShouldBe("0");
        }

        [Fact]
        public async Task Stream_Read_WithLength_ReadsExactCount()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New('hello world')
                return s:Read(5)
            ");
            r.String.ShouldBe("hello");
        }

        // SetByte / PeekByte extra forms
        [Fact]
        public async Task Stream_SetByte_WithoutPosition_WritesAtCursorAndAdvances()
        {
            using KitsuneEngine engine = new();

            // SetByte(value) with no position writes at the current cursor and
            // advances it, just like WriteByte but without the 0-255 range guard.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New('ABC')
                s:Seek(1)
                s:SetByte(88)   -- 'X'
                s:Seek(0)
                return s:Read()
            ");
            r.String.ShouldBe("AXC");
        }

        [Fact]
        public async Task Stream_PeekByte_AtExplicitPosition_LeavesOriginalCursor()
        {
            using KitsuneEngine engine = new();

            // PeekByte(pos) peeks at 'pos' without disturbing the current cursor.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New('ABCD')
                s:Seek(2)
                local b = s:PeekByte(0)   -- peek at 'A' (65) while cursor is at 2
                return tostring(b) .. '|' .. tostring(s:pos())
            ");
            r.String.ShouldBe("65|2");
        }

        [Fact]
        public async Task Stream_PeekByte_RequiresReadAndSeek_NotADistinctFlag()
        {
            using KitsuneEngine engine = new();

            // PeekStreamByte is gated on CAP_READ + CAP_SEEK — there is no
            // separate CAP_PEEK flag.  A backend with both returns a real value;
            // a backend with only CAP_READ (no seek) returns -1.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local OPEN, CLOSE, READ = 0, 1, 2
                local CAP_READ = 1
                local s = Stream.New(function(op, len)
                    if op == OPEN  then return CAP_READ end
                    if op == CLOSE then return true end
                    if op == READ  then return 'x' end
                end)
                local noSeek = s:PeekByte()
                -- Memory stream has both CAP_READ and CAP_SEEK: peek must work.
                local m = Stream.New('AB')
                local withSeek = m:PeekByte()
                return tostring(noSeek) .. '|' .. tostring(withSeek)
            ");
            r.String.ShouldBe("-1|65");
        }

        // Capability-guard return values
        [Fact]
        public async Task Stream_Seek_NonSeekable_ReturnsFalse()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local OPEN, CLOSE, CAP_WRITE = 0, 1, 2
                local s = Stream.New(function(op)
                    if op == OPEN  then return CAP_WRITE end
                    if op == CLOSE then return true end
                end)
                return tostring(s:Seek(0))
            ");
            r.String.ShouldBe("false");
        }

        [Fact]
        public async Task Stream_Pos_NonSeekable_ReturnsNil()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local OPEN, CLOSE, CAP_WRITE = 0, 1, 2
                local s = Stream.New(function(op)
                    if op == OPEN  then return CAP_WRITE end
                    if op == CLOSE then return true end
                end)
                return tostring(s:pos())
            ");
            r.String.ShouldBe("nil");
        }

        [Fact]
        public async Task Stream_Len_WriteOnly_ReturnsNil()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local OPEN, CLOSE, CAP_WRITE = 0, 1, 2
                local s = Stream.New(function(op)
                    if op == OPEN  then return CAP_WRITE end
                    if op == CLOSE then return true end
                end)
                return tostring(s:len())
            ");
            r.String.ShouldBe("nil");
        }

        // WriteByte boundary and range
        [Fact]
        public async Task Stream_WriteByte_OutOfRange_ReturnsFalse()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New()
                return tostring(s:WriteByte(256)) .. ':' .. tostring(s:WriteByte(-1))
            ");
            r.String.ShouldBe("false:false");
        }

        [Fact]
        public async Task Stream_WriteByte_Boundaries_RoundTrip()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New()
                s:WriteByte(0)
                s:WriteByte(255)
                s:Seek(0)
                return tostring(s:ReadByte()) .. ':' .. tostring(s:ReadByte())
            ");
            r.String.ShouldBe("0:255");
        }

        // Signed short
        [Fact]
        public async Task Stream_WriteShort_NegativeValue_RoundTrips()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New()
                s:WriteShort(-100)
                s:Seek(0)
                return tostring(s:ReadShort())
            ");
            r.String.ShouldBe("-100");
        }

        // ReadUtf8 extended coverage
        [Fact]
        public async Task Stream_ReadUtf8_MultiByte_ReturnsCodepoint()
        {
            using KitsuneEngine engine = new();

            // U+00E9 (é) encodes as 0xC3 0xA9 in UTF-8.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New()
                s:WriteByte(0xC3)
                s:WriteByte(0xA9)
                s:Seek(0)
                local bytes, cp = s:ReadUtf8()
                return #bytes .. '|' .. tostring(cp)
            ");
            r.String.ShouldBe("2|233");
        }

        [Fact]
        public async Task Stream_ReadUtf8_InvalidLeadByte_ReturnsNil()
        {
            using KitsuneEngine engine = new();

            // 0xFF is not a valid UTF-8 lead byte; ReadUtf8 must return nil.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New()
                s:WriteByte(0xFF)
                s:Seek(0)
                return tostring(s:ReadUtf8())
            ");
            r.String.ShouldBe("nil");
        }

        // WriteUtf8 Latin-1 conversion
        [Fact]
        public async Task Stream_WriteUtf8_HighByte_ConvertedToUtf8Pair()
        {
            using KitsuneEngine engine = new();

            // WriteUtf8 treats the input string as Latin-1 and re-encodes to UTF-8.
            // Latin-1 0xE9 (é) must produce the two-byte sequence 0xC3 0xA9.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New()
                s:WriteUtf8('\xE9')
                local _, info = s:GetInfo()
                s:Seek(0)
                local b1 = s:ReadByte()
                local b2 = s:ReadByte()
                return tostring(info.len) .. '|' .. tostring(b1) .. '|' .. tostring(b2)
            ");
            r.String.ShouldBe("2|195|169");
        }

        // Compress / Decompress error paths
        [Fact]
        public async Task Stream_Compress_NonReadableSource_ReturnsNilAndError()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local OPEN, CLOSE, CAP_WRITE = 0, 1, 2
                local s = Stream.New(function(op)
                    if op == OPEN  then return CAP_WRITE end
                    if op == CLOSE then return true end
                end)
                local result, err = s:Compress()
                return tostring(result) .. '|' .. type(err)
            ");
            r.String.ShouldBe("nil|string");
        }

        [Fact]
        public async Task Stream_Decompress_NonReadableSource_ReturnsNilAndError()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local OPEN, CLOSE, CAP_WRITE = 0, 1, 2
                local s = Stream.New(function(op)
                    if op == OPEN  then return CAP_WRITE end
                    if op == CLOSE then return true end
                end)
                local result, err = s:Decompress()
                return tostring(result) .. '|' .. type(err)
            ");
            r.String.ShouldBe("nil|string");
        }

        [Fact]
        public async Task Stream_Compress_NonWritableDest_ReturnsNilAndError()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local src = Stream.New()
                src:Write(string.rep('a', 100))
                local OPEN, CLOSE, CAP_READ = 0, 1, 1
                local ronly = Stream.New(function(op, len)
                    if op == OPEN  then return CAP_READ end
                    if op == CLOSE then return true end
                    if op == 2     then return '' end
                end)
                local result, err = src:Compress(nil, ronly)
                return tostring(result) .. '|' .. type(err)
            ");
            r.String.ShouldBe("nil|string");
        }

        // Misc stream operations
        [Fact]
        public async Task Stream_Close_ExplicitCall_DoesNotCrash()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New()
                local before = s:Write('hello')
                s:Close()
                local after = s:Write('x')
                return before .. '|' .. after .. '|' .. tostring(s:Read(1))
            ");
            r.String.ShouldBe("5|0|nil");
        }

        [Fact]
        public async Task Stream_GetInfo_MemoryStream_TypeIsMemory()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New()
                s:Write('test')
                local _, info = s:GetInfo()
                return info.type
            ");
            r.String.ShouldBe("memory");
        }

        // Hardware
        // Hardware readings that a machine may not have return nil; those tests skip
        // instead of passing, so a run shows which checks did not happen.
        [SkippableFact]
        public async Task Hardware_CpuName_ReturnsNonEmptyStringOrNil()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local n = Hardware.CpuName()
                if n == nil then return 'absent' end
                return type(n) .. '|len>0=' .. tostring(#n > 0)
            ");
            Skip.If(r == "absent", "Hardware.CpuName() is not available on this machine");
            r.String.ShouldBe("string|len>0=true");
        }

        [Fact]
        public async Task Hardware_Memory_ReturnsTableWithExpectedFields()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m = Hardware.Memory()
                if m == nil then return 'nil' end
                return 'TotalPhys:' .. type(m.TotalPhys) .. ':>0=' .. tostring(m.TotalPhys > 0)
                    .. '|AvailPhys:' .. type(m.AvailPhys) .. ':>=0=' .. tostring(m.AvailPhys >= 0)
                    .. '|TotalSwap:' .. type(m.TotalSwap) .. ':>=0=' .. tostring(m.TotalSwap >= 0)
                    .. '|AvailSwap:' .. type(m.AvailSwap) .. ':>=0=' .. tostring(m.AvailSwap >= 0)
                    .. '|LoadPercent:' .. type(m.LoadPercent) .. ':>=0=' .. tostring(m.LoadPercent >= 0)
                    .. ':<=100=' .. tostring(m.LoadPercent <= 100)
            ");
            r.String.ShouldBe("TotalPhys:number:>0=true|AvailPhys:number:>=0=true|TotalSwap:number:>=0=true"
                + "|AvailSwap:number:>=0=true|LoadPercent:number:>=0=true:<=100=true");
        }

        [Fact]
        public async Task Hardware_Memory_AvailPhysLessThanOrEqualTotalPhys()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m = Hardware.Memory()
                return tostring(m ~= nil) .. '|avail<=total=' .. tostring(m.AvailPhys <= m.TotalPhys)
            ");
            r.String.ShouldBe("true|avail<=total=true");
        }

        [SkippableFact]
        public async Task Hardware_CpuLoad_ReturnsNumberOrNil()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local v = Hardware.CpuLoad()
                if v == nil then return 'absent' end
                return tostring(type(v) == 'number')
            ");
            Skip.If(r == "absent", "Hardware.CpuLoad() is not available on this machine");
            r.String.ShouldBe("true");
        }

        [SkippableFact]
        public async Task Hardware_CpuLoad_SecondCallInRange()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                Hardware.CpuLoad()   -- prime baseline
                Sleep(100)
                local v = Hardware.CpuLoad()
                if v == nil then return 'absent' end
                return 'v>=0=' .. tostring(v >= 0) .. '|v<=100=' .. tostring(v <= 100)
            ");
            Skip.If(r == "absent", "Hardware.CpuLoad() is not available on this machine");
            r.String.ShouldBe("v>=0=true|v<=100=true");
        }

        [Fact]
        public async Task Hardware_CpuThreadsLoad_ReturnsTable()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = Hardware.CpuThreadsLoad()
                return tostring(type(t) == 'table')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Hardware_CpuThreadsLoad_ValuesArePercentages()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = Hardware.CpuThreadsLoad()
                for k, v in pairs(t) do
                    if type(k) ~= 'string' then return 'bad key' end
                    if type(v) ~= 'number' then return 'bad value' end
                    if v < 0 or v > 100 then return 'out of range' end
                end
                return 'true'
            ");
            r.String.ShouldBe("true");
        }

        [SkippableFact]
        public async Task Hardware_DiskIO_EntriesHaveNonNegativeRates()
        {
            using KitsuneEngine engine = new();

            // The first call only primes the baseline (needed on Linux); the second reports the rates.
            LuaValue r = await engine.ExecuteStringAsync(@"
                Hardware.DiskIO()
                Sleep(200)
                local t = Hardware.DiskIO()
                local n = 0
                for name, io in pairs(t) do
                    n = n + 1
                    if type(name) ~= 'string' or #name == 0 then return 'bad name' end
                    if type(io) ~= 'table' then return 'bad entry ' .. name end
                    for _, field in ipairs({ 'ReadBytesPerSec', 'WriteBytesPerSec' }) do
                        local v = io[field]
                        if v ~= nil and (type(v) ~= 'number' or v ~= v or v < 0) then
                            return 'bad ' .. field .. ' of ' .. name
                        end
                    end
                    local active = io.ActivePercent
                    if active ~= nil and (type(active) ~= 'number' or active < 0 or active > 100) then
                        return 'bad ActivePercent of ' .. name
                    end
                end
                if n == 0 then return 'absent' end
                return 'ok'
            ");
            Skip.If(r == "absent", "Hardware.DiskIO() reports no disks on this machine");
            r.String.ShouldBe("ok");
        }

        [SkippableFact]
        public async Task Hardware_DiskIO_EachCallReturnsAFreshTable()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                Hardware.DiskIO()
                Sleep(100)
                local a = Hardware.DiskIO()
                local b = Hardware.DiskIO()
                if next(a) == nil then return 'absent' end
                return tostring(type(a) == 'table' and type(b) == 'table' and a ~= b)
            ");
            Skip.If(r == "absent", "Hardware.DiskIO() reports no disks on this machine");
            r.String.ShouldBe("true");
        }

        [SkippableFact]
        public async Task Hardware_NetworkIO_EntriesHaveConsistentNonNegativeRates()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                Hardware.NetworkIO()
                Sleep(200)
                local t = Hardware.NetworkIO()
                local n = 0
                for name, io in pairs(t) do
                    n = n + 1
                    if type(name) ~= 'string' or #name == 0 then return 'bad name' end
                    if type(io) ~= 'table' then return 'bad entry ' .. name end
                    for _, field in ipairs({ 'RecvBytesPerSec', 'SendBytesPerSec', 'TotalBytesPerSec' }) do
                        local v = io[field]
                        if v ~= nil and (type(v) ~= 'number' or v ~= v or v < 0) then
                            return 'bad ' .. field .. ' of ' .. name
                        end
                    end
                    if io.RecvBytesPerSec and io.SendBytesPerSec and io.TotalBytesPerSec
                        and math.abs(io.TotalBytesPerSec - (io.RecvBytesPerSec + io.SendBytesPerSec)) > 1e-6 then
                        return 'Total is not Recv + Send for ' .. name
                    end
                end
                if n == 0 then return 'absent' end
                return 'ok'
            ");
            Skip.If(r == "absent", "Hardware.NetworkIO() reports no adapters on this machine");
            r.String.ShouldBe("ok");
        }

        [SkippableFact]
        public async Task Hardware_NetworkIO_EachCallReturnsAFreshTable()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                Hardware.NetworkIO()
                Sleep(100)
                local a = Hardware.NetworkIO()
                local b = Hardware.NetworkIO()
                if next(a) == nil then return 'absent' end
                return tostring(type(a) == 'table' and type(b) == 'table' and a ~= b)
            ");
            Skip.If(r == "absent", "Hardware.NetworkIO() reports no adapters on this machine");
            r.String.ShouldBe("true");
        }

        [SkippableFact]
        public async Task Hardware_GpuMemory_AdapterEntriesHaveMemoryFields()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = Hardware.GpuMemory()
                if t == nil then return 'absent' end
                for adapter, m in pairs(t) do
                    if type(adapter) ~= 'string' then return 'bad adapter key' end
                    if type(m) ~= 'table' then return 'bad adapter value' end
                    if type(m.DedicatedUsageMB) ~= 'number' then return 'bad DedicatedUsageMB' end
                    if type(m.SharedUsageMB)    ~= 'number' then return 'bad SharedUsageMB' end
                    if type(m.TotalCommittedMB) ~= 'number' then return 'bad TotalCommittedMB' end
                end
                return 'true'
            ");
            Skip.If(r == "absent", "Hardware.GpuMemory() is not available on this machine");
            r.String.ShouldBe("true");
        }

        [SkippableFact]
        public async Task Hardware_GpuLoad_EngineValuesArePercentages()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = Hardware.GpuLoad()
                if t == nil then return 'absent' end
                for adapter, engines in pairs(t) do
                    if type(adapter) ~= 'string' then return 'bad adapter key' end
                    if type(engines) ~= 'table'  then return 'bad engines value' end
                    for etype, pct in pairs(engines) do
                        if type(etype) ~= 'string' then return 'bad engine key' end
                        if type(pct)   ~= 'number' then return 'bad engine value' end
                        if pct < 0 or pct > 100    then return 'out of range' end
                    end
                end
                return 'true'
            ");
            Skip.If(r == "absent", "Hardware.GpuLoad() is not available on this machine");
            r.String.ShouldBe("true");
        }

        [SkippableFact]
        public async Task Hardware_NvidiaSmi_GpuEntriesAreWellFormed()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = Hardware.NvidiaSmi()
                if t == nil then return 'absent' end
                if type(t.Gpus) ~= 'table' then return 'missing Gpus' end
                for i, g in ipairs(t.Gpus) do
                    if math.type(g.Index) ~= 'integer' then return 'bad Index' end
                    if type(g.Name) ~= 'string' then return 'bad Name' end
                    for _, k in ipairs({ 'GpuUtilPercent', 'MemoryUtilPercent', 'FanPercent' }) do
                        local v = g[k]
                        if v ~= nil and (v < 0 or v > 100) then return k .. ' out of range' end
                    end
                    if g.MemoryUsedMB and g.MemoryTotalMB and g.MemoryUsedMB > g.MemoryTotalMB then
                        return 'used > total'
                    end
                    if type(g.Processes) ~= 'table' then return 'missing Processes' end
                    for _, p in ipairs(g.Processes) do
                        if math.type(p.Pid) ~= 'integer' then return 'bad Pid' end
                        if p.Type ~= 'C' and p.Type ~= 'G' and p.Type ~= 'C+G' then return 'bad Type' end
                    end
                end
                return 'true'
            ");
            Skip.If(r == "absent", "Hardware.NvidiaSmi() is not available on this machine (no NVIDIA driver)");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Hardware_NvidiaSetPowerLimit_UnknownGpuReturnsNilAndMessage()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local ok, err = Hardware.NvidiaSetPowerLimit(9999, 100)
                return tostring(ok) .. '|' .. type(err) .. '|len>0=' .. tostring(type(err) == 'string' and #err > 0)
            ");
            r.String.ShouldBe("nil|string|len>0=true");
        }

        [SkippableFact]
        public async Task Hardware_CpuTemp_ValuesAreReasonableWhenPresent()
        {
            using KitsuneEngine engine = new();

            // Each entry is {Name=string, Value=number} in -10..150°C
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = Hardware.CpuTemp()
                if t == nil then return 'absent' end
                for _, entry in ipairs(t) do
                    if type(entry.Name)  ~= 'string' then return 'false' end
                    if type(entry.Value) ~= 'number' then return 'false' end
                    if entry.Value < -10 or entry.Value > 150 then return 'false' end
                end
                return 'true'
            ");
            Skip.If(r == "absent", "Hardware.CpuTemp() is not available on this machine");
            r.String.ShouldBe("true");
        }

        [SkippableFact]
        public async Task Hardware_Battery_FieldTypesAreCorrectWhenPresent()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local b = Hardware.Battery()
                if b == nil then return 'absent' end
                if type(b.ACLine)   ~= 'boolean' then return 'bad ACLine'   end
                if type(b.Charging) ~= 'boolean' then return 'bad Charging' end
                if b.Percent ~= nil and (type(b.Percent) ~= 'number' or b.Percent < 0 or b.Percent > 100) then
                    return 'bad Percent'
                end
                if b.SecondsRemaining ~= nil and type(b.SecondsRemaining) ~= 'number' then
                    return 'bad SecondsRemaining'
                end
                return 'true'
            ");
            Skip.If(r == "absent", "Hardware.Battery() reports no battery on this machine");
            r.String.ShouldBe("true");
        }

        // Process
        [Fact]
        public async Task Process_All_ReturnsTableWithAtLeastOneEntry()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local p = Process.All()
                local n = 0
                for _ in pairs(p) do n = n + 1 end
                return tostring(n > 0)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Process_All_KeysAreIntegersValuesAreStrings()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local p = Process.All()
                for k, v in pairs(p) do
                    if type(k) ~= 'number' or type(v) ~= 'string' then return 'false' end
                end
                return 'true'
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Process_Open_CurrentProcess_ReturnsNonNil()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return tostring(Process.Open() ~= nil)");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Process_GetID_CurrentProcess_ReturnsPositiveInteger()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local p = Process.Open()
                local id = p:GetID()
                return tostring(math.type(id)) .. '|id>0=' .. tostring(id > 0)
            ");
            r.String.ShouldBe("integer|id>0=true");
        }

        [Fact]
        public async Task Process_GetName_CurrentProcess_ReturnsNonEmptyString()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local p = Process.Open()
                local name = p:GetName()
                return type(name) .. '|len>0=' .. tostring(#name > 0)
            ");
            r.String.ShouldBe("string|len>0=true");
        }

        [Fact]
        public async Task Process_GetRAM_CurrentProcess_ReturnsPositiveNumber()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local p = Process.Open()
                return tostring(p:GetRAM() > 0)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Process_Open_InvalidPid_ReturnsNil()
        {
            using KitsuneEngine engine = new();

            // PID 2147483647 (INT32_MAX) is above both Linux PID_MAX and any real Windows PID.
            LuaValue r = await engine.ExecuteStringAsync("return tostring(Process.Open(2147483647) == nil)");
            r.String.ShouldBe("true");
        }

        // GetCPU and Threads are only registered on Windows.
        [WindowsOnlyFact]
        public async Task Process_GetCPU_CurrentProcess_IsPercentageInRange()
        {
            using KitsuneEngine engine = new();

            // The first reading needs a measurable interval since Open; without one it returns nil.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local p = Process.Open()
                Sleep(100)
                local v = p:GetCPU()
                return math.type(v) .. '|finite=' .. tostring(v == v and v ~= math.huge)
                    .. '|>=0=' .. tostring(v >= 0) .. '|<=100=' .. tostring(v <= 101)
            ");
            r.String.ShouldBe("float|finite=true|>=0=true|<=100=true");
        }

        [WindowsOnlyFact]
        public async Task Process_GetCPU_AfterBusyLoop_ReportsPositiveLoad()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local p = Process.Open()
                Sleep(100)
                p:GetCPU()
                local start = os.clock()
                while os.clock() - start < 0.3 do end
                local v = p:GetCPU()
                return tostring(v > 0) .. '|' .. tostring(v <= 101)
            ");
            r.String.ShouldBe("true|true");
        }

        [WindowsOnlyFact]
        public async Task Process_GetCPU_BackToBackCalls_ReturnNilOrFinitePercentage()
        {
            using KitsuneEngine engine = new();

            // The system clock ticks every 1-16 ms, so most of these calls see no elapsed time.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local p = Process.Open()
                local nils, valid, invalid = 0, 0, 0
                for i = 1, 2000 do
                    local v = p:GetCPU()
                    if v == nil then nils = nils + 1
                    elseif v == v and v >= 0 and v <= 101 then valid = valid + 1
                    else invalid = invalid + 1 end
                end
                return 'nil>0=' .. tostring(nils > 0) .. '|invalid=' .. invalid
            ");
            r.String.ShouldBe("nil>0=true|invalid=0");
        }

        [WindowsOnlyFact]
        public async Task Process_GetCPU_NotAProcess_Throws()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local ok, err = pcall(Process.Open().GetCPU, 5)
                return tostring(ok) .. '|' .. tostring(err):match('LuaProcess expected, got number')
            ");
            r.String.ShouldBe("false|LuaProcess expected, got number");
        }

        [WindowsOnlyFact]
        public async Task Process_Threads_CurrentProcess_ListsWellFormedThreads()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local threads, err = Process.Open():Threads()
                if not threads then return 'nil|' .. tostring(err) end
                local seen, unique, wellFormed = {}, true, true
                for _, t in ipairs(threads) do
                    if seen[t.ID] then unique = false end
                    seen[t.ID] = true
                    if math.type(t.ID) ~= 'integer' or t.ID <= 0
                        or math.type(t.BasePrio) ~= 'integer'
                        or math.type(t.DeltaPrio) ~= 'integer' then
                        wellFormed = false
                    end
                end
                return 'count>=1=' .. tostring(#threads >= 1)
                    .. '|unique=' .. tostring(unique)
                    .. '|wellFormed=' .. tostring(wellFormed)
            ");
            r.String.ShouldBe("count>=1=true|unique=true|wellFormed=true");
        }

        [WindowsOnlyFact]
        public async Task Process_Threads_StartedChild_HasItsOwnThreads()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local proc = Process.Start(nil, 'cmd /c ping -n 3 127.0.0.1 > nul', nil, true)
                assert(proc, 'Process.Start returned nil')
                local threads = proc:Threads()
                local own = Process.Open():Threads()
                local ownIds = {}
                for _, t in ipairs(own) do ownIds[t.ID] = true end
                local overlap = false
                for _, t in ipairs(threads) do
                    if ownIds[t.ID] then overlap = true end
                end
                proc:Stop(0)
                return 'count>=1=' .. tostring(#threads >= 1) .. '|overlap=' .. tostring(overlap)
            ");
            r.String.ShouldBe("count>=1=true|overlap=false");
        }

        [WindowsOnlyFact]
        public async Task Process_Threads_NotAProcess_Throws()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local ok, err = pcall(Process.Open().Threads, {})
                return tostring(ok) .. '|' .. tostring(err):match('LuaProcess expected, got table')
            ");
            r.String.ShouldBe("false|LuaProcess expected, got table");
        }

        [Fact]
        public async Task Process_Tostring_ReturnsNonEmptyString()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local p = Process.Open()
                local s = tostring(p)
                return type(s) .. '|len>0=' .. tostring(#s > 0)
            ");
            r.String.ShouldBe("string|len>0=true");
        }

        [AnnoyingFact]
        public async Task Process_Start_ReturnsHandle()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local is_win = package.config:sub(1,1) == '\\'
                local cmd = is_win and 'cmd /c echo hello' or 'echo hello'
                local proc = Process.Start(nil, cmd, nil, false, false)
                return tostring(proc ~= nil)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Process_Start_ReadFromPipe_ContainsOutput()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local is_win = package.config:sub(1,1) == '\\'
                local cmd = is_win and 'cmd /c echo hello' or 'echo hello'
                -- noconsole=true so stdout goes to the pipe, not a new console window
                local proc = Process.Start(nil, cmd, nil, true, true)
                assert(proc, 'Process.Start returned nil')
                -- ReadFromPipe does not block, so poll until the output arrives.
                local out = ''
                local deadline = os.time() + 10
                while not out:find('hello') and os.time() < deadline do
                    local chunk = proc:ReadFromPipe()
                    if chunk then out = out .. chunk else Sleep(20) end
                end
                return tostring(out:find('hello') ~= nil)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Process_Start_NonAsciiWorkingDirectory_IsUsed()
        {
            using KitsuneEngine engine = new();

            // The child writes a marker file into its working directory, whose name has
            // characters outside the ANSI code page and a quote (Linux wraps it in 'cd ...').
            LuaValue r = await engine.ExecuteStringAsync(@"
                local is_win = package.config:sub(1,1) == '\\'
                local sep = package.config:sub(1,1)
                local dir = FileSystem.GetTempFileName() .. ""_pr'oc_\xc5\x81\xe6\xb5\x8b""
                FileSystem.CreateDirectory(dir)
                local cmd = is_win and 'cmd /c echo x> marker.txt' or 'echo x > marker.txt'
                local proc = Process.Start(nil, cmd, dir, true, false)
                local found = false
                for i = 1, 200 do
                    if FileSystem.GetFileInfo(dir .. sep .. 'marker.txt') then
                        found = true
                        break
                    end
                    Sleep(50)
                end
                Sleep(50)
                FileSystem.Delete(dir .. sep .. 'marker.txt')
                FileSystem.RemoveDirectory(dir)
                return tostring(proc ~= nil) .. '|' .. tostring(found)
            ");
            r.String.ShouldBe("true|true");
        }

        [AnnoyingFact]
        public async Task Process_Start_ReadErrorFromPipe_ReturnsNilOrString()
        {
            using KitsuneEngine engine = new();

            LuaValue r = await engine.ExecuteStringAsync(@"
                local is_win = package.config:sub(1,1) == '\\'
                local cmd = is_win and 'cmd /c echo err 1>&2' or ""sh -c 'echo err 1>&2'""
                local proc = Process.Start(nil, cmd, nil, true, true)
                assert(proc, 'Process.Start returned nil')
                local out = ''
                local deadline = os.time() + 10
                while not out:find('err') and os.time() < deadline do
                    local chunk = proc:ReadErrorFromPipe()
                    if chunk then out = out .. chunk else Sleep(20) end
                end
                return tostring(out:find('err') ~= nil)
            ");
            r.String.ShouldBe("true");
        }

        [AnnoyingFact]
        public async Task Process_GetExitCode_RunningProcess_ReturnsNil()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local is_win = package.config:sub(1,1) == '\\'
                local cmd = is_win and 'cmd /c ping 127.0.0.1 -n 10 >nul 2>&1' or 'sleep 10'
                local proc = Process.Start(nil, cmd, nil, false, false)
                assert(proc, 'Process.Start returned nil')
                local code = proc:GetExitCode()
                proc:Stop()
                return tostring(code == nil)
            ");
            r.String.ShouldBe("true");
        }

        [AnnoyingFact]
        public async Task Process_Stop_RunningProcess_ReturnsTrue()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local is_win = package.config:sub(1,1) == '\\'
                local cmd = is_win and 'cmd /c ping 127.0.0.1 -n 10 >nul 2>&1' or 'sleep 10'
                local proc = Process.Start(nil, cmd, nil, false, false)
                assert(proc, 'Process.Start returned nil')
                return tostring(proc:Stop() == true)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Process_GetExitCode_CompletedProcess_ReturnsNumber()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local is_win = package.config:sub(1,1) == '\\'
                local cmd = is_win and 'cmd /c exit 0' or 'true'
                local proc = Process.Start(nil, cmd, nil, true, false)
                assert(proc, 'Process.Start returned nil')
                local code = nil
                for _ = 1, 200 do
                    code = proc:GetExitCode()
                    if code ~= nil then break end
                    Sleep(50)
                end
                return tostring(type(code) == 'number')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Process_GetExitCode_SameValueOnMultipleCalls()
        {
            using KitsuneEngine engine = new();

            // The exit status must be cached after the first successful query (Linux
            // uses a cached waitpid result; Windows re-queries the process handle).
            LuaValue r = await engine.ExecuteStringAsync(@"
                local is_win = package.config:sub(1,1) == '\\'
                local cmd = is_win and 'cmd /c exit 0' or 'true'
                local proc = Process.Start(nil, cmd, nil, true, false)
                assert(proc, 'Process.Start returned nil')
                local c1 = nil
                for _ = 1, 200 do
                    c1 = proc:GetExitCode()
                    if c1 ~= nil then break end
                    Sleep(50)
                end
                local c2 = proc:GetExitCode()
                return 'c1~=nil=' .. tostring(c1 ~= nil) .. '|c1==c2=' .. tostring(c1 == c2)
            ");
            r.String.ShouldBe("c1~=nil=true|c1==c2=true");
        }

        [AnnoyingFact]
        public async Task Process_ReadFromPipe_WithoutRedirect_ReturnsNil()
        {
            using KitsuneEngine engine = new();

            // A process started without pipe redirect has no stdout fd; must return nil.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local is_win = package.config:sub(1,1) == '\\'
                local cmd = is_win and 'cmd /c exit 0' or 'true'
                local proc = Process.Start(nil, cmd, nil, false, false)
                assert(proc, 'Process.Start returned nil')
                return tostring(proc:ReadFromPipe() == nil)
            ");
            r.String.ShouldBe("true");
        }

        [AnnoyingFact]
        public async Task Process_WriteToPipe_ReturnsPositiveBytesWritten()
        {
            using KitsuneEngine engine = new();

            // cat (Linux) / cmd /c more (Windows) block on stdin; write must succeed
            // and return the byte count before we stop the process.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local is_win = package.config:sub(1,1) == '\\'
                local cmd = is_win and 'cmd /c more' or 'cat'
                local proc = Process.Start(nil, cmd, nil, false, 7)
                assert(proc, 'Process.Start returned nil')
                local written = proc:WriteToPipe('hello\n')
                proc:Stop()
                return type(written) .. '|written>0=' .. tostring(type(written) == 'number' and written > 0)
            ");
            r.String.ShouldBe("number|written>0=true");
        }

        [AnnoyingFact]
        public async Task Process_GetID_StartedProcess_ReturnsPositiveInteger()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local is_win = package.config:sub(1,1) == '\\'
                local cmd = is_win and 'cmd /c ping 127.0.0.1 -n 5 >nul 2>&1' or 'sleep 5'
                local proc = Process.Start(nil, cmd, nil, false, false)
                assert(proc, 'Process.Start returned nil')
                local id = proc:GetID()
                proc:Stop()
                return tostring(math.type(id)) .. '|id>0=' .. tostring(id > 0)
            ");
            r.String.ShouldBe("integer|id>0=true");
        }

        // Async stream (CreateChunked / HasData / CSV / Compress)
        // All tests that involve yielding coroutines use the helper below.
        [Fact]
        public async Task Stream_CreateChunked_IsNotNil()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(RunCoroutine + MakeChunkedStream + @"
                local result
                run(function()
                    local cs = makeChunkedStream({'a', 'b'})
                    result = type(cs) .. ':' .. tostring(cs:Read()) .. tostring(cs:Read()) .. ':' .. tostring(cs:Read())
                end)
                return result
            ");
            r.String.ShouldBe("userdata:ab:nil");
        }

        [Fact]
        public async Task Stream_CreateChunked_PosIsAlwaysNil()
        {
            using KitsuneEngine engine = new();

            // Async streams have no STREAM_CAP_SEEK; pos() returns nil like all non-seekable streams.
            LuaValue r = await engine.ExecuteStringAsync(MakeChunkedStream + @"
                local cs = makeChunkedStream({'hello'})
                return tostring(cs:pos() == nil)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Stream_CreateChunked_LenIsZeroBeforeFirstRead()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(MakeChunkedStream + @"
                local cs = makeChunkedStream({'hello'})
                return tostring(cs:len() == 0)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Stream_HasData_SyncStream_ReturnsBytesRemaining()
        {
            using KitsuneEngine engine = new();

            // Sync streams return the number of bytes remaining (falsy false at EOF,
            // truthy positive integer when data is buffered).
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New()
                s:Write('hello')
                s:Seek(0)
                local available = s:HasData()   -- 5 bytes remain
                s:Read()                        -- consume all
                local atEnd = s:HasData()       -- 0 bytes remain -> false
                return tostring(available) .. '|' .. tostring(atEnd)
            ");
            r.String.ShouldBe("5|false");
        }

        [Fact]
        public async Task Stream_HasData_AsyncStream_FalseBeforeYield()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(MakeChunkedStream + @"
                local cs = makeChunkedStream({'data'})
                return tostring(cs:HasData() == false)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Stream_Closed_HasData_ReturnsMinusOne()
        {
            using KitsuneEngine engine = new();

            // A closed (zeroed) stream returns -1 from HasData so callers can
            // distinguish "stream alive but no data yet" (false) from
            // "stream is dead" (-1) and break out of streaming loops cleanly.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New()
                s:Write('hello')
                s:Close()
                return tostring(s:HasData() == -1)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Stream_Closed_Read_ReturnsNil()
        {
            using KitsuneEngine engine = new();

            // Reading from a closed stream returns nil regardless of what was
            // written before Close().  No STREAM_CAP_READ on a zeroed stream.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New()
                s:Write('hello')
                s:Close()
                return tostring(s:Read() == nil)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Stream_Closed_Write_ReturnsZero()
        {
            using KitsuneEngine engine = new();

            // Writing to a closed stream returns 0 (bytes written).
            // No STREAM_CAP_WRITE on a zeroed stream.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New()
                s:Close()
                return tostring(s:Write('x') == 0)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Stream_Closed_Dead_Distinguishable_From_NoData()
        {
            using KitsuneEngine engine = new();

            // The full contract: false = alive/waiting, -1 = dead.
            // An alive stream with no data ready must return false, not -1.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local alive = Stream.New()   -- empty, no data at pos=0 after Create
                alive:Seek(0)
                local alive_hd = alive:HasData()  -- 0 bytes remaining -> false

                local dead = Stream.New()
                dead:Close()
                local dead_hd  = dead:HasData()   -- zeroed -> -1

                return tostring(alive_hd) .. '|' .. tostring(dead_hd)
            ");
            r.String.ShouldBe("false|-1");
        }

        [Fact]
        public async Task Stream_CreateChunked_DeliversChunksInOrder()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(RunCoroutine + MakeChunkedStream + @"
                local result
                run(function()
                    local cs = makeChunkedStream({'alpha', 'beta', 'gamma'})
                    local a = cs:Read()
                    local b = cs:Read()
                    local c = cs:Read()
                    result = tostring(a) .. '|' .. tostring(b) .. '|' .. tostring(c)
                end)
                return result
            ");
            r.String.ShouldBe("alpha|beta|gamma");
        }

        [Fact]
        public async Task Stream_CreateChunked_ReturnsNilAfterLastChunk()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(RunCoroutine + MakeChunkedStream + @"
                run(function()
                    local cs = makeChunkedStream({'only'})
                    cs:Read()
                    local eof = cs:Read()
                    assert(eof == nil, 'expected nil at EOF, got: ' .. tostring(eof))
                end)
                return 'ok'
            ");
            r.String.ShouldBe("ok");
        }

        [Fact]
        public async Task Stream_CreateChunked_EmptyTable_ImmediateEof()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(RunCoroutine + MakeChunkedStream + @"
                run(function()
                    local cs = makeChunkedStream({})
                    local v = cs:Read()
                    assert(v == nil, 'empty chunked stream should return nil, got: ' .. tostring(v))
                end)
                return 'ok'
            ");
            r.String.ShouldBe("ok");
        }

        [Fact]
        public async Task Stream_HasData_TrueAfterYield()
        {
            using KitsuneEngine engine = new();

            // The chunked stream yields once before each chunk.
            // After the first yield HasData() returns true (pending=true).
            LuaValue r = await engine.ExecuteStringAsync(MakeChunkedStream + @"
                local cs = makeChunkedStream({'data'})
                local co = coroutine.create(function() cs:Read() end)
                coroutine.resume(co)   -- yields once; pending = true
                return tostring(cs:HasData() == true)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Stream_LenNonZero_AfterYield()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(MakeChunkedStream + @"
                local cs = makeChunkedStream({'data'})
                local co = coroutine.create(function() cs:Read() end)
                coroutine.resume(co)
                return tostring(cs:len() > 0)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task CSV_Read_AsyncStream_SimpleRows()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(RunCoroutine + MakeChunkedStream + @"
                local result
                run(function()
                    local cs = makeChunkedStream({'a,b,c\n', '1,2,3\n', '4,5,6\n'})
                    local rows = {}
                    for row in CSV.New():DecodeFromFunction(cs) do rows[#rows + 1] = row end
                    result = #rows .. '|' .. tostring(rows[1][1]) .. ':' .. tostring(rows[1][3])
                        .. '|' .. tostring(rows[2][1]) .. ':' .. tostring(rows[2][3])
                        .. '|' .. tostring(rows[3][1]) .. ':' .. tostring(rows[3][3])
                end)
                return result
            ");
            r.String.ShouldBe("3|a:c|1:3|4:6");
        }

        [Fact]
        public async Task CSV_Read_AsyncStream_RowSpanningMultipleChunks()
        {
            using KitsuneEngine engine = new();

            // "hello" and ",world\n" arrive in separate chunks — must be joined.
            LuaValue r = await engine.ExecuteStringAsync(RunCoroutine + MakeChunkedStream + @"
                local result
                run(function()
                    local cs = makeChunkedStream({'hello', ',world\n', 'foo,bar\n'})
                    local rows = {}
                    for row in CSV.New():DecodeFromFunction(cs) do rows[#rows + 1] = row end
                    result = #rows .. '|' .. tostring(rows[1][1]) .. '|' .. tostring(rows[1][2])
                        .. '|' .. tostring(rows[2][1]) .. '|' .. tostring(rows[2][2])
                end)
                return result
            ");
            r.String.ShouldBe("2|hello|world|foo|bar");
        }

        [Fact]
        public async Task Stream_Compress_AsyncSource_RoundTrip()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(RunCoroutine + MakeChunkedStream + @"
                run(function()
                    local original = 'the quick brown fox jumps over the lazy dog'
                    local cs = makeChunkedStream({'the quick ', 'brown fox ', 'jumps over ', 'the lazy dog'})
                    local compressed = Stream.Compress(cs)
                    assert(compressed ~= nil, 'Compress returned nil')
                    local decompressed = Stream.Decompress(compressed)
                    assert(decompressed ~= nil, 'Decompress returned nil')
                    local result = decompressed:Read()
                    assert(result == original,
                        'round-trip mismatch\nexpected: ' .. original .. '\ngot: ' .. tostring(result))
                end)
                return 'ok'
            ");
            r.String.ShouldBe("ok");
        }

        [Fact]
        public async Task Stream_Decompress_AsyncSource_RoundTrip()
        {
            using KitsuneEngine engine = new();

            // Compress sync then decompress via a non-seekable Lua fn backend,
            // exercising the fn-backend read path inside DecompressStream.
            LuaValue r = await engine.ExecuteStringAsync(RunCoroutine + @"
                run(function()
                    local src = Stream.New()
                    src:Write('hello compressed world')
                    src:Seek(0)
                    local compressed = Stream.Compress(src)
                    compressed:Seek(0)
                    local compBytes = compressed:Read()
                    assert(type(compBytes) == 'string')
                    local pos = 1
                    local fnSrc = Stream.New(function(op, len)
                        if op == 0 then return 1 end
                        if op == 1 then return true end
                        if op == 2 then
                            if pos > #compBytes then return nil end
                            local n = len > 0 and math.min(len, #compBytes - pos + 1) or (#compBytes - pos + 1)
                            local chunk = compBytes:sub(pos, pos + n - 1)
                            pos = pos + n
                            return chunk
                        end
                    end)
                    local decompressed = fnSrc:Decompress()
                    assert(decompressed ~= nil)
                    local result = decompressed:Read()
                    assert(result == 'hello compressed world',
                        'fn-backend decompress mismatch: ' .. tostring(result))
                end)
                return 'ok'
            ");
            r.String.ShouldBe("ok");
        }

        // Function-backend socket simulation
        // These tests pass a Lua function backend to Stream.New() to simulate a
        // network socket that delivers data in small increments.  The READ handler
        // is called via lua_callk, so Sleep() inside it yields cooperatively without
        // raising "attempt to yield across a C-call boundary" (see
        // Stream_FunctionBackend_SleepInReadHandler_YieldsCorrectly and
        // CSV_FunctionBackendSocket_SleepInReadHandler_ParsesRows).  These particular
        // tests omit Sleep to stay fast and deterministic; "slow delivery" is instead
        // simulated by returning at most N bytes per Read() call, forcing each consumer
        // (CSV, Compress, JSON) to issue multiple reads.  This exercises the same
        // multi-read code paths that real network sockets exercise at runtime.
        [Fact]
        public async Task Stream_FunctionBackendSocket_Read_DeliversAllChunks()
        {
            using KitsuneEngine engine = new();

            // Baseline: repeated Read() calls assemble the full payload even when
            // the backend returns data 4 bytes at a time.
            LuaValue r = await engine.ExecuteStringAsync(SocketPrologue + @"
                local payload = 'hello from the socket'
                local pos = 1
                local s = Stream.New(function(op, len)
                    if op == OPEN  then return CAP_READ end
                    if op == CLOSE then return true end
                    if op == READ  then
                        if pos > #payload then return nil end
                        local chunk = payload:sub(pos, pos + 3)  -- 4 bytes at a time
                        pos = pos + 4
                        return chunk
                    end
                end)
                local buf = ''
                local chunk = s:Read()
                while chunk do
                    buf = buf .. chunk
                    chunk = s:Read()
                end
                return buf
            ");
            r.String.ShouldBe("hello from the socket");
        }

        [Fact]
        public async Task CSV_FunctionBackendSocket_ParsesChunkedRows()
        {
            using KitsuneEngine engine = new();

            // CSV DecodeFromFunction with a function-backend stream that returns
            // 8 bytes per Read() call.  Rows and field boundaries deliberately
            // fall inside chunk boundaries so the refill/accumulate logic is exercised.
            LuaValue r = await engine.ExecuteStringAsync(SocketPrologue + @"
                local data = 'col1,col2,col3\nval1,val2,val3\nfoo,bar,baz\n'
                local pos = 1
                local s = Stream.New(function(op, len)
                    if op == OPEN  then return CAP_READ end
                    if op == CLOSE then return true end
                    if op == READ  then
                        if pos > #data then return nil end
                        local chunk = data:sub(pos, pos + 7)  -- 8 bytes at a time
                        pos = pos + 8
                        return chunk
                    end
                end)
                local rows = {}
                for row in CSV.New():DecodeFromFunction(s) do
                    rows[#rows + 1] = tostring(row[1]) .. ':' .. tostring(row[2]) .. ':' .. tostring(row[3])
                end
                return table.concat(rows, '|')
            ");
            r.String.ShouldBe("col1:col2:col3|val1:val2:val3|foo:bar:baz");
        }

        [Fact]
        public async Task CSV_FunctionBackendSocket_AutoDetectSemicolon_Chunked()
        {
            using KitsuneEngine engine = new();

            // Auto-detect with chunked delivery: the delimiter must be sniffed after
            // enough chunks have been accumulated to see a complete line.
            LuaValue r = await engine.ExecuteStringAsync(SocketPrologue + @"
                local data = 'name;age;city\nalice;30;paris\nbob;25;berlin\n'
                local pos = 1
                local s = Stream.New(function(op, len)
                    if op == OPEN  then return CAP_READ end
                    if op == CLOSE then return true end
                    if op == READ  then
                        if pos > #data then return nil end
                        local chunk = data:sub(pos, pos + 5)  -- 6 bytes at a time
                        pos = pos + 6
                        return chunk
                    end
                end)
                local rows = {}
                for row in CSV.New():DecodeFromFunction(s) do
                    rows[#rows + 1] = tostring(row[1]) .. ':' .. tostring(row[3])
                end
                return table.concat(rows, '|')
            ");
            r.String.ShouldBe("name:city|alice:paris|bob:berlin");
        }

        [Fact]
        public async Task Stream_FunctionBackendSocket_Compress_RoundTrip()
        {
            using KitsuneEngine engine = new();

            // Compress reads from the stream in up to 64 KiB chunks; the backend
            // returns 16 bytes per call, so many reads are needed.  The decompressed
            // output must exactly match the original payload.
            LuaValue r = await engine.ExecuteStringAsync(SocketPrologue + @"
                local payload = string.rep('kitsune socket data! ', 30)
                local pos = 1
                local s = Stream.New(function(op, len)
                    if op == OPEN  then return CAP_READ end
                    if op == CLOSE then return true end
                    if op == READ  then
                        if pos > #payload then return false end
                        local chunk = payload:sub(pos, pos + 15)  -- 16 bytes at a time
                        pos = pos + 16
                        return chunk
                    end
                end)
                local compressed   = s:Compress()
                local decompressed = compressed:Decompress()
                return tostring(decompressed:Read() == payload)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Json_FunctionBackendSocket_DecodeFromStream_ParsesChunkedJson()
        {
            using KitsuneEngine engine = new();

            // DecodeFromStream calls lua_stream_read_chunk ? StreamRead in a loop.
            // The backend returns 6 bytes per call so the decoder must assemble the
            // full JSON object across many reads.
            LuaValue r = await engine.ExecuteStringAsync(SocketPrologue + @"
                local jsonStr = '{""name"":""kitsune"",""version"":4,""active"":true}'
                local pos = 1
                local s = Stream.New(function(op, len)
                    if op == OPEN  then return CAP_READ end
                    if op == CLOSE then return true end
                    if op == READ  then
                        if pos > #jsonStr then return nil end
                        local chunk = jsonStr:sub(pos, pos + 5)  -- 6 bytes at a time
                        pos = pos + 6
                        return chunk
                    end
                end)
                local j = Json.New()
                local t = j:DecodeFromStream(s)
                return tostring(t.name) .. '|' .. tostring(t.version) .. '|' .. tostring(t.active)
            ");
            r.String.ShouldBe("kitsune|4|true");
        }

        [Fact]
        public async Task Stream_FunctionBackendSocket_HasData_NilWithoutHandler()
        {
            using KitsuneEngine engine = new();

            // A function backend dispatches HasData() as STREAM_OP_HASDATA; with no handler
            // for it the documented result is nil.
            LuaValue r = await engine.ExecuteStringAsync(SocketPrologue + @"
                local s = Stream.New(function(op, len)
                    if op == OPEN  then return CAP_READ end
                    if op == CLOSE then return true end
                    if op == READ  then return 'data' end
                end)
                -- The fn backend has no getlen/curpos vtable; STREAM_OP_HASDATA
                -- is dispatched and the function returns nil (no handler) which
                -- is falsy — callers should treat nil as 'no data available yet'.
                local hd = s:HasData()
                return tostring(hd == nil)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Stream_FunctionBackend_SleepInReadHandler_YieldsCorrectly()
        {
            using KitsuneEngine engine = new();

            // ReadLuaStream uses lua_callk for fn backends, so Sleep() inside
            // the READ handler can yield the coroutine without hitting
            // "attempt to yield across a C-call boundary".
            LuaValue r = await engine.ExecuteStringAsync(RunCoroutine + SocketPrologue + @"
                run(function()
                    local data = 'hello world'
                    local pos = 1
                    local s = Stream.New(function(op, len)
                        if op == OPEN  then return CAP_READ end
                        if op == CLOSE then return true end
                        if op == READ  then
                            if pos > #data then return nil end
                            Sleep(5)   -- yield to scheduler; must not raise an error
                            local chunk = data:sub(pos, pos + 3)
                            pos = pos + 4
                            return chunk
                        end
                    end)
                    local buf = ''
                    local chunk = s:Read()
                    while chunk do
                        buf = buf .. chunk
                        chunk = s:Read()
                    end
                    assert(buf == data, 'expected [' .. data .. '] got [' .. buf .. ']')
                end)
                return 'ok'
            ");
            r.String.ShouldBe("ok");
        }

        [Fact]
        public async Task CSV_FunctionBackendSocket_SleepInReadHandler_ParsesRows()
        {
            using KitsuneEngine engine = new();

            // End-to-end: CSV DecodeFromFunction on a fn-backend stream whose
            // READ handler calls Sleep between chunks.  Exercises the full
            // CsvStreamIterator ? lua_callk ? ReadLuaStream ? lua_callk(fn) ? Sleep chain.
            LuaValue r = await engine.ExecuteStringAsync(RunCoroutine + SocketPrologue + @"
                run(function()
                    local data = 'a,b,c\n1,2,3\n4,5,6\n'
                    local pos = 1
                    local s = Stream.New(function(op, len)
                        if op == OPEN  then return CAP_READ end
                        if op == CLOSE then return true end
                        if op == READ  then
                            if pos > #data then return nil end
                            Sleep(5)
                            local chunk = data:sub(pos, pos + 5)  -- 6 bytes at a time
                            pos = pos + 6
                            return chunk
                        end
                    end)
                    local rows = {}
                    for row in CSV.New():DecodeFromFunction(s) do
                        rows[#rows + 1] = tostring(row[1]) .. ':' .. tostring(row[2]) .. ':' .. tostring(row[3])
                    end
                    assert(#rows == 3, 'expected 3 rows got ' .. #rows)
                    assert(rows[1] == 'a:b:c',   rows[1])
                    assert(rows[2] == '1:2:3',   rows[2])
                    assert(rows[3] == '4:5:6',   rows[3])
                end)
                return 'ok'
            ");
            r.String.ShouldBe("ok");
        }

        // Xml
        // All operations require an instance (Xml.New() or Xml.New()).

        // Instance creation
        [Fact]
        public async Task Xml_New_ReturnsUserdata()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return type(Xml.New())");
            r.String.ShouldBe("userdata");
        }

        [Fact]
        public async Task Xml_Dispose_CanBeCalledExplicitly()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local xml = Xml.New()
                local first = xml:Dispose()
                local second = xml:Dispose()
                return tostring(first) .. '|' .. tostring(second)
            ");
            r.String.ShouldBe("nil|nil");
        }

        [Fact]
        public async Task Xml_New_CalledOnInstance_ReturnsNewInstance()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local a = Xml.New()
                local b = a:New()
                local doc = b:Decode('<hello/>')
                return tostring(doc ~= nil) .. '|' .. tostring(doc and doc.tag)
            ");
            r.String.ShouldBe("true|hello");
        }

        // Decode
        [Fact]
        public async Task Xml_Decode_SimpleElement_ReturnsTable()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local xml = Xml.New()
                local doc = xml:Decode('<root/>')
                return tostring(type(doc) == 'table')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Xml_Decode_Tag_IsCorrect()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local xml = Xml.New()
                local doc = xml:Decode('<person/>')
                return doc.tag
            ");
            r.String.ShouldBe("person");
        }

        [Fact]
        public async Task Xml_Decode_NoAttributes_AttrIsEmptyTable()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local xml = Xml.New()
                local doc = xml:Decode('<root/>')
                return type(doc.attr) .. '|' .. #doc.attr
            ");
            r.String.ShouldBe("table|0");
        }

        [Fact]
        public async Task Xml_Decode_SingleAttribute_KeyAndValueCorrect()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local xml = Xml.New()
                local doc = xml:Decode('<item id=""42""/>')
                return tostring(doc.attr[1].key) .. '|' .. tostring(doc.attr[1].value)
            ");
            r.String.ShouldBe("id|42");
        }

        [Fact]
        public async Task Xml_Decode_MultipleAttributes_AllPresent()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local xml = Xml.New()
                local doc = xml:Decode('<item id=""1"" active=""true""/>')
                return tostring(#doc.attr == 2)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Xml_Decode_TextContent_IsCorrect()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local xml = Xml.New()
                local doc = xml:Decode('<name>Alice</name>')
                return doc.text
            ");
            r.String.ShouldBe("Alice");
        }

        [Fact]
        public async Task Xml_Decode_NoTextContent_TextIsEmptyString()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local xml = Xml.New()
                local doc = xml:Decode('<empty/>')
                return tostring(doc.text == '')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Xml_Decode_NoChildren_ChildrenIsEmptyTable()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local xml = Xml.New()
                local doc = xml:Decode('<leaf/>')
                return type(doc.children) .. '|' .. #doc.children
            ");
            r.String.ShouldBe("table|0");
        }

        [Fact]
        public async Task Xml_Decode_SingleChild_ChildTagCorrect()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local xml = Xml.New()
                local doc = xml:Decode('<root><child/></root>')
                return doc.children[1].tag
            ");
            r.String.ShouldBe("child");
        }

        [Fact]
        public async Task Xml_Decode_MultipleChildren_CountIsCorrect()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local xml = Xml.New()
                local doc = xml:Decode('<root><a/><b/><c/></root>')
                return tostring(#doc.children == 3)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Xml_Decode_NestedChildren_DeepAccess()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local xml = Xml.New()
                local doc = xml:Decode('<a><b><c>deep</c></b></a>')
                return doc.children[1].children[1].text
            ");
            r.String.ShouldBe("deep");
        }

        [Fact]
        public async Task Xml_Decode_FullNode_AllFieldsPresent()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local xml = Xml.New()
                local doc = xml:Decode('<person id=""1"" active=""true""><name>Alice</name><score>42</score></person>')
                return table.concat({tostring(doc.tag), #doc.attr, tostring(doc.attr[1].key), tostring(doc.attr[1].value),
                    #doc.children, tostring(doc.children[1].tag), tostring(doc.children[1].text),
                    tostring(doc.children[2].tag), tostring(doc.children[2].text)}, '|')
            ");
            r.String.ShouldBe("person|2|id|1|2|name|Alice|score|42");
        }

        [Fact]
        public async Task Xml_Decode_InvalidXml_ReturnsNilAndError()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local xml = Xml.New()
                local doc, err = xml:Decode('not < valid > xml <<<')
                return tostring(doc) .. '|' .. type(err)
            ");
            r.String.ShouldBe("nil|string");
        }

        [Fact]
        public async Task Xml_Decode_EmptyString_ReturnsNilAndError()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local xml = Xml.New()
                local doc, err = xml:Decode('')
                return tostring(doc) .. '|' .. type(err)
            ");
            r.String.ShouldBe("nil|string");
        }

        [Fact]
        public async Task Xml_Decode_WithXmlDeclaration_ReturnsRootElement()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local xml = Xml.New()
                local doc = xml:Decode('<?xml version=""1.0"" encoding=""UTF-8""?><root/>')
                return doc.tag
            ");
            r.String.ShouldBe("root");
        }

        [Fact]
        public async Task Xml_Decode_CommentsIgnored_NotInChildren()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local xml = Xml.New()
                local doc = xml:Decode('<root><!-- comment --><child/></root>')
                return #doc.children .. '|' .. tostring(doc.children[1].tag)
            ");
            r.String.ShouldBe("1|child");
        }

        [Fact]
        public async Task Xml_Decode_AttributeOrder_Preserved()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local xml = Xml.New()
                local doc = xml:Decode('<item a=""1"" b=""2"" c=""3""/>')
                return tostring(doc.attr[1].key) .. '|' .. tostring(doc.attr[2].key) .. '|' .. tostring(doc.attr[3].key)
            ");
            r.String.ShouldBe("a|b|c");
        }

        [Fact]
        public async Task Xml_Decode_ChildrenOrder_Preserved()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local xml = Xml.New()
                local doc = xml:Decode('<root><first/><second/><third/></root>')
                return tostring(doc.children[1].tag) .. '|' .. tostring(doc.children[2].tag) .. '|' .. tostring(doc.children[3].tag)
            ");
            r.String.ShouldBe("first|second|third");
        }

        [Fact]
        public async Task Xml_Decode_InstanceReuse_MultipleCalls()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local xml = Xml.New()
                local d1  = xml:Decode('<a/>')
                local d2  = xml:Decode('<b/>')
                return tostring(d1.tag) .. '|' .. tostring(d2.tag)
            ");
            r.String.ShouldBe("a|b");
        }

        // Encode
        [Fact]
        public async Task Xml_Encode_ReturnsString()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local xml = Xml.New()
                local s   = xml:Encode({ tag='root', attr={}, text='', children={} })
                return type(s) .. '|len>0=' .. tostring(#s > 0)
            ");
            r.String.ShouldBe("string|len>0=true");
        }

        [Fact]
        public async Task Xml_Encode_ContainsXmlDeclaration()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local xml = Xml.New()
                local s   = xml:Encode({ tag='root', attr={}, text='', children={} })
                return tostring(s:find('<?xml') ~= nil)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Xml_Encode_ContainsTag()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local xml = Xml.New()
                local s   = xml:Encode({ tag='person', attr={}, text='', children={} })
                return tostring(s:find('<person') ~= nil)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Xml_Encode_SingleAttribute_AppearsInOutput()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local xml = Xml.New()
                local s   = xml:Encode({ tag='item', attr={{ key='id', value='42' }}, text='', children={} })
                return tostring(s:find('id=""42""') ~= nil)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Xml_Encode_TextContent_AppearsInOutput()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local xml = Xml.New()
                local s   = xml:Encode({ tag='name', attr={}, text='Alice', children={} })
                return tostring(s:find('Alice') ~= nil)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Xml_Encode_MissingTag_RaisesError()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local xml = Xml.New()
                local ok, err = pcall(function()
                    xml:Encode({ tag='', attr={}, text='', children={} })
                end)
                return tostring(ok) .. '|' .. type(err)
            ");
            r.String.ShouldBe("false|string");
        }

        [Fact]
        public async Task Xml_Encode_NonTableArg_RaisesError()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local xml = Xml.New()
                local ok, err = pcall(function() xml:Encode('not a table') end)
                return tostring(not ok)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Xml_Encode_IndentFlag_ProducesNewlines()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local xml = Xml.New(true)
                local s   = xml:Encode({ tag='root', attr={}, text='', children={
                    { tag='child', attr={}, text='', children={} }
                }})
                return tostring(s:find('\n') ~= nil)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Xml_Encode_CompactFlag_NoIndentNewlines()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local xml = Xml.New(false)
                local s   = xml:Encode({ tag='root', attr={}, text='', children={
                    { tag='child', attr={}, text='', children={} }
                }})
                -- compact may still have a newline after the declaration line;
                -- check that there is no indentation whitespace (tab or leading spaces before <child)
                return 'noTabIndent=' .. tostring(s:find('\t<child') == nil) .. '|noSpaceIndent=' .. tostring(s:find('  <child') == nil)
            ");
            r.String.ShouldBe("noTabIndent=true|noSpaceIndent=true");
        }

        [Fact]
        public async Task Xml_Encode_IsDeterministic()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local xml = Xml.New()
                local node = { tag='root', attr={{ key='x', value='1' }}, text='hello', children={} }
                return tostring(xml:Encode(node) == xml:Encode(node))
            ");
            r.String.ShouldBe("true");
        }

        // Round-trip (Encode then Decode)
        [Fact]
        public async Task Xml_RoundTrip_Tag_Preserved()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local xml  = Xml.New()
                local node = { tag='person', attr={}, text='', children={} }
                local doc  = xml:Decode(xml:Encode(node))
                return doc.tag
            ");
            r.String.ShouldBe("person");
        }

        [Fact]
        public async Task Xml_RoundTrip_SingleAttribute_Preserved()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local xml  = Xml.New()
                local node = { tag='item', attr={{ key='id', value='7' }}, text='', children={} }
                local doc  = xml:Decode(xml:Encode(node))
                return tostring(doc.attr[1].key) .. '|' .. tostring(doc.attr[1].value)
            ");
            r.String.ShouldBe("id|7");
        }

        [Fact]
        public async Task Xml_RoundTrip_MultipleAttributes_AllPreserved()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local xml  = Xml.New()
                local node = { tag='item', attr={{ key='a', value='1' }, { key='b', value='2' }}, text='', children={} }
                local doc  = xml:Decode(xml:Encode(node))
                return #doc.attr .. '|' .. tostring(doc.attr[1].key) .. '|' .. tostring(doc.attr[2].key)
            ");
            r.String.ShouldBe("2|a|b");
        }

        [Fact]
        public async Task Xml_RoundTrip_TextContent_Preserved()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local xml  = Xml.New()
                local node = { tag='name', attr={}, text='Alice', children={} }
                local doc  = xml:Decode(xml:Encode(node))
                return doc.text
            ");
            r.String.ShouldBe("Alice");
        }

        [Fact]
        public async Task Xml_RoundTrip_SingleChild_Preserved()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local xml  = Xml.New()
                local node = { tag='root', attr={}, text='', children={
                    { tag='child', attr={}, text='value', children={} }
                }}
                local doc = xml:Decode(xml:Encode(node))
                return #doc.children .. '|' .. tostring(doc.children[1].tag) .. '|' .. tostring(doc.children[1].text)
            ");
            r.String.ShouldBe("1|child|value");
        }

        [Fact]
        public async Task Xml_RoundTrip_MultipleChildren_AllPreserved()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local xml  = Xml.New()
                local node = { tag='root', attr={}, text='', children={
                    { tag='a', attr={}, text='1', children={} },
                    { tag='b', attr={}, text='2', children={} },
                    { tag='c', attr={}, text='3', children={} },
                }}
                local doc = xml:Decode(xml:Encode(node))
                return #doc.children .. '|' .. tostring(doc.children[2].tag) .. '|' .. tostring(doc.children[2].text)
            ");
            r.String.ShouldBe("3|b|2");
        }

        [Fact]
        public async Task Xml_RoundTrip_NestedChildren_Preserved()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local xml  = Xml.New()
                local node = { tag='a', attr={}, text='', children={
                    { tag='b', attr={}, text='', children={
                        { tag='c', attr={}, text='deep', children={} }
                    }}
                }}
                local doc = xml:Decode(xml:Encode(node))
                return doc.children[1].children[1].text
            ");
            r.String.ShouldBe("deep");
        }

        [Fact]
        public async Task Xml_RoundTrip_FullNode_AllFieldsCorrect()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local xml  = Xml.New()
                local node = {
                    tag  = 'person',
                    attr = { {key='id', value='1'}, {key='active', value='true'} },
                    text = '',
                    children = {
                        { tag='name',  attr={}, text='Alice', children={} },
                        { tag='score', attr={}, text='42',    children={} },
                    }
                }
                local doc = xml:Decode(xml:Encode(node))
                return table.concat({tostring(doc.tag), #doc.attr, tostring(doc.attr[1].key), tostring(doc.attr[1].value),
                    #doc.children, tostring(doc.children[1].tag), tostring(doc.children[1].text),
                    tostring(doc.children[2].text)}, '|')
            ");
            r.String.ShouldBe("person|2|id|1|2|name|Alice|42");
        }

        [Fact]
        public async Task Xml_RoundTrip_InstanceReuse_BothCorrect()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local xml = Xml.New()
                local n1  = { tag='first',  attr={}, text='one', children={} }
                local n2  = { tag='second', attr={}, text='two', children={} }
                local d1  = xml:Decode(xml:Encode(n1))
                local d2  = xml:Decode(xml:Encode(n2))
                return tostring(d1.tag) .. '|' .. tostring(d1.text) .. '|' .. tostring(d2.tag) .. '|' .. tostring(d2.text)
            ");
            r.String.ShouldBe("first|one|second|two");
        }

        [Fact]
        public async Task Xml_RoundTrip_EmptyTextAndChildren_Preserved()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local xml  = Xml.New()
                local node = { tag='empty', attr={}, text='', children={} }
                local doc  = xml:Decode(xml:Encode(node))
                return '[' .. tostring(doc.text) .. ']|' .. #doc.children
            ");
            r.String.ShouldBe("[]|0");
        }

        [Fact]
        public async Task Xml_New_CalledOnInstance_WithTrue_ProducesIndented()
        {
            // Regression: xml:New(true) must pass indent=true even though arg1 is the userdata.
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local a    = Xml.New()
                local b    = a:New(true)
                local node = { tag='root', attr={}, text='', children={
                    { tag='child', attr={}, text='', children={} }
                }}
                return tostring(b:Encode(node):find('\n') ~= nil)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Xml_Encode_DeeplyNested_RaisesError()
        {
            // Regression: encode must raise an error rather than C-stack-overflow
            // when nesting exceeds the 512-level guard.
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local xml = Xml.New()
                local root = { tag='a', attr={}, text='', children={} }
                local cur = root
                for i = 1, 520 do
                    local child = { tag='a', attr={}, text='', children={} }
                    cur.children = { child }
                    cur = child
                end
                local ok, err = pcall(function() xml:Encode(root) end)
                return tostring(ok) .. '|' .. type(err)
            ");
            r.String.ShouldBe("false|string");
        }

        [Fact]
        public async Task Xml_Decode_DeeplyNested_RaisesError()
        {
            // Regression: decode must raise an error rather than C-stack-overflow
            // when nesting exceeds the 512-level guard.
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local xml   = Xml.New()
                local open  = string.rep('<a>', 520)
                local close = string.rep('</a>', 520)
                local ok, err = pcall(function() xml:Decode(open .. close) end)
                return tostring(ok) .. '|' .. type(err)
            ");
            r.String.ShouldBe("false|string");
        }

        [Fact]
        public async Task Xml_Encode_MissingTagOnChild_RaisesError()
        {
            // The longjmp-safe encode_protected path must propagate child errors cleanly.
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local xml  = Xml.New()
                local node = { tag='root', attr={}, text='', children={
                    { tag='', attr={}, text='', children={} }
                }}
                local ok, err = pcall(function() xml:Encode(node) end)
                return tostring(ok) .. '|' .. type(err)
            ");
            r.String.ShouldBe("false|string");
        }

        [Fact]
        public async Task Xml_Decode_NonStringArg_RaisesError()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local xml = Xml.New()
                local ok, err = pcall(function() xml:Decode(42) end)
                return tostring(ok) .. '|' .. type(err)
            ");
            r.String.ShouldBe("false|string");
        }

        [Fact]
        public async Task Xml_Decode_WhitespaceOnly_ReturnsNilAndError()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local xml = Xml.New()
                local doc, err = xml:Decode('   ')
                return tostring(doc) .. '|' .. type(err)
            ");
            r.String.ShouldBe("nil|string");
        }

        [Fact]
        public async Task Xml_Encode_TextWithSpecialChars_EscapedCorrectly()
        {
            // < > & in text must be XML-escaped so the output round-trips.
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local xml  = Xml.New()
                local node = { tag='data', attr={}, text='a < b & c > d', children={} }
                local doc  = xml:Decode(xml:Encode(node))
                return doc.text
            ");
            r.String.ShouldBe("a < b & c > d");
        }

        [Fact]
        public async Task Xml_Encode_AttributeWithSpecialChars_EscapedCorrectly()
        {
            // Attribute values containing quotes must survive a round-trip.
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local xml  = Xml.New()
                local node = { tag='item', attr={{ key='note', value='a&b' }}, text='', children={} }
                local doc  = xml:Decode(xml:Encode(node))
                return doc.attr[1].value
            ");
            r.String.ShouldBe("a&b");
        }

        [Fact]
        public async Task Xml_Decode_CdataSection_IncludedInText()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local xml = Xml.New()
                local doc = xml:Decode('<root><![CDATA[hello cdata]]></root>')
                return doc.text
            ");
            r.String.ShouldBe("hello cdata");
        }

        [Fact]
        public async Task Xml_Decode_MixedPcdataAndCdata_Concatenated()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local xml = Xml.New()
                local doc = xml:Decode('<root>hello <![CDATA[world]]></root>')
                return doc.text
            ");
            r.String.ShouldBe("hello world");
        }

        // MsgPack
        // All operations require an instance (MsgPack.New() or MsgPack.New()).

        // Instance creation
        [Fact]
        public async Task MsgPack_New_ReturnsUserdata()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return type(MsgPack.New())");
            r.String.ShouldBe("userdata");
        }

        [Fact]
        public async Task MsgPack_Tostring_ReturnsNonEmptyString()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return type(tostring(MsgPack.New())) .. '|len>0=' .. tostring(#tostring(MsgPack.New()) > 0)");
            r.String.ShouldBe("string|len>0=true");
        }

        [Fact]
        public async Task MsgPack_Dispose_CanBeCalledExplicitly()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m = MsgPack.New()
                local first = m:Dispose()
                local second = m:Dispose()
                return tostring(first) .. '|' .. tostring(second)
            ");
            r.String.ShouldBe("nil|nil");
        }

        // Basic type round-trips
        [Fact]
        public async Task MsgPack_Nil_RoundTrips()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m = MsgPack.New()
                return tostring(m:Decode(m:Encode(nil)) == nil)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task MsgPack_BooleanTrue_RoundTrips()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m = MsgPack.New()
                return tostring(m:Decode(m:Encode(true)) == true)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task MsgPack_BooleanFalse_RoundTrips()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m = MsgPack.New()
                return tostring(m:Decode(m:Encode(false)) == false)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task MsgPack_Integer_RoundTrips()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m = MsgPack.New()
                local v = m:Decode(m:Encode(42))
                return tostring(v) .. '|' .. tostring(math.type(v))
            ");
            r.String.ShouldBe("42|integer");
        }

        [Fact]
        public async Task MsgPack_NegativeInteger_RoundTrips()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m = MsgPack.New()
                return tostring(m:Decode(m:Encode(-1000)) == -1000)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task MsgPack_MaxInt64_RoundTrips()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m   = MsgPack.New()
                local max = math.maxinteger
                return tostring(m:Decode(m:Encode(max)) == max)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task MsgPack_MinInt64_RoundTrips()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m   = MsgPack.New()
                local min = math.mininteger
                return tostring(m:Decode(m:Encode(min)) == min)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task MsgPack_Float_RoundTrips()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m = MsgPack.New()
                local v = m:Decode(m:Encode(3.14))
                return tostring(math.type(v)) .. '|diff<1e-10=' .. tostring(math.abs(v - 3.14) < 1e-10)
            ");
            r.String.ShouldBe("float|diff<1e-10=true");
        }

        [Fact]
        public async Task MsgPack_String_RoundTrips()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m = MsgPack.New()
                return tostring(m:Decode(m:Encode('hello')) == 'hello')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task MsgPack_EmptyString_RoundTrips()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m = MsgPack.New()
                return tostring(m:Decode(m:Encode('')) == '')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task MsgPack_StringWithNullBytes_RoundTrips()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m = MsgPack.New()
                local s = 'a\0b\0c'
                return tostring(m:Decode(m:Encode(s)) == s)
            ");
            r.String.ShouldBe("true");
        }

        // Table round-trips
        [Fact]
        public async Task MsgPack_SequenceTable_EncodesAsArray()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m = MsgPack.New()
                local t = m:Decode(m:Encode({10, 20, 30}))
                return tostring(t[1]) .. '|' .. tostring(t[2]) .. '|' .. tostring(t[3])
            ");
            r.String.ShouldBe("10|20|30");
        }

        [Fact]
        public async Task MsgPack_StringKeyTable_EncodesAsMap()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m = MsgPack.New()
                local t = m:Decode(m:Encode({name = 'kitsune', version = 1}))
                return tostring(t.name) .. '|' .. tostring(t.version)
            ");
            r.String.ShouldBe("kitsune|1");
        }

        [Fact]
        public async Task MsgPack_EmptyTable_EncodesAsEmptyArray()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m = MsgPack.New()
                local t = m:Decode(m:Encode({}))
                return tostring(type(t) == 'table')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task MsgPack_NestedTable_RoundTrips()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m = MsgPack.New()
                local t = m:Decode(m:Encode({a = {b = {c = 99}}}))
                return tostring(t.a.b.c == 99)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task MsgPack_AllBasicTypes_RoundTrip()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m    = MsgPack.New()
                local orig = {
                    s   = 'hello',
                    n   = 42,
                    f   = 3.14,
                    bt  = true,
                    bf  = false,
                    arr = {1, 2, 3},
                    obj = {nested = 'value'},
                }
                local t = m:Decode(m:Encode(orig))
                return table.concat({tostring(t.s), tostring(t.n), 'f~3.14=' .. tostring(math.abs(t.f - 3.14) < 1e-10),
                    tostring(t.bt), tostring(t.bf), #t.arr, tostring(t.arr[2]), tostring(t.obj.nested)}, '|')
            ");
            r.String.ShouldBe("hello|42|f~3.14=true|true|false|3|2|value");
        }

        [Fact]
        public async Task MsgPack_InstanceReuse_MultipleCalls()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m  = MsgPack.New()
                local s1 = m:Encode({a = 1})
                local s2 = m:Encode({b = 2})
                local t1 = m:Decode(s1)
                local t2 = m:Decode(s2)
                return tostring(t1.a) .. '|' .. tostring(t2.b) .. '|' .. tostring(t1.b) .. '|' .. tostring(t2.a)
            ");
            r.String.ShouldBe("1|2|nil|nil");
        }

        // Encode returns binary string
        [Fact]
        public async Task MsgPack_Encode_ReturnsString()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return type(MsgPack.New():Encode(42))");
            r.String.ShouldBe("string");
        }

        [Fact]
        public async Task MsgPack_Encode_DifferentValues_ProduceDifferentBytes()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m = MsgPack.New()
                return tostring(m:Encode(1) ~= m:Encode(2))
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task MsgPack_Encode_IsDeterministic()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m = MsgPack.New()
                return tostring(m:Encode('hello') == m:Encode('hello'))
            ");
            r.String.ShouldBe("true");
        }

        // Unrepresentable types encode as nil
        [Fact]
        public async Task MsgPack_Function_EncodesAsNil()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m = MsgPack.New()
                return tostring(m:Decode(m:Encode(function() end)) == nil)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task MsgPack_Thread_EncodesAsNil()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m = MsgPack.New()
                return tostring(m:Decode(m:Encode(coroutine.create(function() end))) == nil)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task MsgPack_UnserializableInArray_EncodesSlotAsNil()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m = MsgPack.New()
                local t = m:Decode(m:Encode({1, function() end, 3}))
                return tostring(t[1]) .. '|' .. tostring(t[2]) .. '|' .. tostring(t[3])
            ");
            r.String.ShouldBe("1|nil|3");
        }

        // Typed userdata encoding as string
        [Fact]
        public async Task MsgPack_Identifier_UUID_EncodesAsCanonicalString()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m  = MsgPack.New()
                local id = Identifier.NewUUID()
                return tostring(m:Decode(m:Encode(id)) == tostring(id))
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task MsgPack_Identifier_OID_EncodesAsCanonicalString()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m  = MsgPack.New()
                local id = Identifier.NewOID()
                return tostring(m:Decode(m:Encode(id)) == tostring(id))
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task MsgPack_DateTime_EncodesAsIso8601String()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m  = MsgPack.New()
                local dt = DateTime.New(2024, 3, 15, 10, 30, 45, 0, 0)
                return tostring(m:Decode(m:Encode(dt)) == tostring(dt))
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task MsgPack_Decimal_EncodesAsString()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m = MsgPack.New()
                local d = Decimal.FromString('99.95')
                return tostring(m:Decode(m:Encode(d)) == tostring(d))
            ");
            r.String.ShouldBe("true");
        }

        // Stream value encoding as bin
        [Fact]
        public async Task MsgPack_Stream_ReadableSeekable_EncodesAsBin()
        {
            using KitsuneEngine engine = new();

            // bin decodes to an in-memory Stream
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m   = MsgPack.New()
                local src = Stream.New('hello')
                local out = m:Decode(m:Encode(src))
                return tostring(type(out) == 'userdata')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task MsgPack_Stream_BinDecodes_ToStreamWithCorrectBytes()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m   = MsgPack.New()
                local src = Stream.New('hello bin')
                local out = m:Decode(m:Encode(src))
                out:Seek(0)
                return out:Read()
            ");
            r.String.ShouldBe("hello bin");
        }

        [Fact]
        public async Task MsgPack_Stream_BinDecodes_PositionAtZero()
        {
            using KitsuneEngine engine = new();

            // Decoded bin stream must be seeked to 0 so the caller can read immediately.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m   = MsgPack.New()
                local src = Stream.New('abc')
                local out = m:Decode(m:Encode(src))
                return tostring(out:pos() == 0)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task MsgPack_Stream_NonReadableSeekable_EncodesAsNil()
        {
            using KitsuneEngine engine = new();

            // A write-only stream has no CAP_READ; must encode as nil.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m = MsgPack.New()
                local s = Stream.New(function(op)
                    if op == 0 then return 2 end   -- CAP_WRITE only
                    if op == 1 then return true end
                end)
                return tostring(m:Decode(m:Encode(s)) == nil)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task MsgPack_Stream_EncodePreservesReadPosition()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m   = MsgPack.New()
                local src = Stream.New('ABCDE')
                src:Seek(3)
                m:Encode(src)
                return tostring(src:pos() == 3)
            ");
            r.String.ShouldBe("true");
        }

        // Recursion detection
        [Fact]
        public async Task MsgPack_RecursionDetected_ThrowsError()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m = MsgPack.New()
                local t = {}
                t.self = t
                local ok, err = pcall(function() m:Encode(t) end)
                return tostring(ok) .. '|' .. tostring(err)
            ");
            r.String.ShouldStartWith("false|");
            r.String.ShouldContain("recursion");
        }

        // Decode error handling
        [Fact]
        public async Task MsgPack_Decode_InvalidBytes_ReturnsNilAndError()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m = MsgPack.New()
                local v, err = m:Decode('\xC1')   -- 0xC1 is never-used in msgpack
                return tostring(v) .. '|' .. type(err)
            ");
            r.String.ShouldBe("nil|string");
        }

        [Fact]
        public async Task MsgPack_Decode_EmptyString_ReturnsNilAndError()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m = MsgPack.New()
                local v, err = m:Decode('')
                return tostring(v) .. '|' .. type(err)
            ");
            r.String.ShouldBe("nil|string");
        }

        [Fact]
        public async Task MsgPack_Decode_TruncatedBytes_ReturnsNilAndError()
        {
            using KitsuneEngine engine = new();

            // Encode a 3-element array then truncate to 1 byte (just the header).
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m    = MsgPack.New()
                local full = m:Encode({1, 2, 3})
                local v, err = m:Decode(full:sub(1, 1))
                return tostring(v) .. '|' .. type(err)
            ");
            r.String.ShouldBe("nil|string");
        }

        [Fact]
        public async Task MsgPack_Decode_ExtraBytes_StillDecodesFirstValue()
        {
            using KitsuneEngine engine = new();

            // msgpack_unpack_next returns EXTRA_BYTES when more data follows;
            // our decode must still return the first value successfully.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m  = MsgPack.New()
                local s1 = m:Encode(42)
                local s2 = m:Encode('hello')
                local v  = m:Decode(s1 .. s2)
                return tostring(v == 42)
            ");
            r.String.ShouldBe("true");
        }

        // Stream I/O
        [Fact]
        public async Task MsgPack_EncodeIntoStream_StreamContainsValidBytes()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m = MsgPack.New()
                local s = Stream.New()
                m:EncodeIntoStream(s, {a = 1, b = 2})
                s:Seek(0)
                local t = m:Decode(s:Read())
                return tostring(t.a) .. '|' .. tostring(t.b)
            ");
            r.String.ShouldBe("1|2");
        }

        [Fact]
        public async Task MsgPack_EncodeIntoStream_ReturnsTrueOnSuccess()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m  = MsgPack.New()
                local s  = Stream.New()
                local ok = m:EncodeIntoStream(s, 42)
                return tostring(ok == true)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task MsgPack_EncodeIntoStream_NonWritableStream_ReturnsFalse()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m = MsgPack.New()
                local s = Stream.New(function(op)
                    if op == 0 then return 1 end   -- CAP_READ only
                    if op == 1 then return true end
                end)
                local ok, err = m:EncodeIntoStream(s, 'test')
                return tostring(ok) .. '|' .. type(err)
            ");
            r.String.ShouldBe("false|string");
        }

        [Fact]
        public async Task MsgPack_DecodeFromStream_RoundTrip()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m = MsgPack.New()
                local s = Stream.New()
                m:EncodeIntoStream(s, {x = 99, y = 'hello', z = true})
                s:Seek(0)
                local t = m:DecodeFromStream(s)
                return tostring(t.x) .. '|' .. tostring(t.y) .. '|' .. tostring(t.z)
            ");
            r.String.ShouldBe("99|hello|true");
        }

        [Fact]
        public async Task MsgPack_DecodeFromStream_NonReadableStream_ReturnsNilAndError()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m = MsgPack.New()
                local s = Stream.New(function(op)
                    if op == 0 then return 2 end   -- CAP_WRITE only
                    if op == 1 then return true end
                end)
                local v, err = m:DecodeFromStream(s)
                return tostring(v) .. '|' .. type(err)
            ");
            r.String.ShouldBe("nil|string");
        }

        [Fact]
        public async Task MsgPack_EncodeIntoStream_AdvancesStreamPosition()
        {
            using KitsuneEngine engine = new();

            // msgpack integer 42 encodes as 1 byte (positive fixint).
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m = MsgPack.New()
                local s = Stream.New()
                m:EncodeIntoStream(s, 42)
                return tostring(s:pos() == 1)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task MsgPack_DecodeFromStream_SeeksBackUnconsumedBytes()
        {
            using KitsuneEngine engine = new();

            // Write two values back-to-back; DecodeFromStream must leave the stream
            // positioned at the start of the second value.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m = MsgPack.New()
                local s = Stream.New()
                m:EncodeIntoStream(s, 'first')
                local split = s:pos()
                m:EncodeIntoStream(s, 'second')
                s:Seek(split)
                local v = m:DecodeFromStream(s)
                return tostring(v == 'second')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task MsgPack_DecodeFromStream_PackedValues_DecodesSequentially()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m = MsgPack.New()
                local s = Stream.New()
                m:EncodeIntoStream(s, {n = 1})
                m:EncodeIntoStream(s, {n = 2})
                m:EncodeIntoStream(s, {n = 3})
                s:Seek(0)
                local a = m:DecodeFromStream(s)
                local b = m:DecodeFromStream(s)
                local c = m:DecodeFromStream(s)
                return tostring(a.n) .. '|' .. tostring(b.n) .. '|' .. tostring(c.n)
            ");
            r.String.ShouldBe("1|2|3");
        }

        [Fact]
        public async Task MsgPack_EncodeDecodeFromStream_LargePayload_AllValuesCorrect()
        {
            using KitsuneEngine engine = new();

            // 1000 integers exercise the encoder across a non-trivial payload size.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m    = MsgPack.New()
                local data = {}
                for i = 1, 1000 do data[i] = i end
                local s = Stream.New()
                m:EncodeIntoStream(s, data)
                s:Seek(0)
                local t = m:DecodeFromStream(s)
                return #t .. '|' .. tostring(t[1]) .. '|' .. tostring(t[500]) .. '|' .. tostring(t[1000])
            ");
            r.String.ShouldBe("1000|1|500|1000");
        }

        // Decode via stream (Decode(stream) delegates to DecodeFromStream)
        [Fact]
        public async Task MsgPack_Decode_AcceptsStream()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m = MsgPack.New()
                local s = Stream.New()
                m:EncodeIntoStream(s, 'from stream')
                s:Seek(0)
                return tostring(m:Decode(s) == 'from stream')
            ");
            r.String.ShouldBe("true");
        }

        // New called on instance
        [Fact]
        public async Task MsgPack_New_CalledOnInstance_ReturnsNewInstance()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local a = MsgPack.New()
                local b = a:New()
                local s = b:Encode('hello')
                return tostring(b:Decode(s) == 'hello')
            ");
            r.String.ShouldBe("true");
        }

        // Yaml
        // All operations require an instance (Yaml.New() or Yaml.New()).
        // Yaml.New(true) selects block/pretty style; Yaml.New() defaults to flow style.
        [Fact]
        public async Task Yaml_New_ReturnsUserdata()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return type(Yaml.New())");
            r.String.ShouldBe("userdata");
        }

        [Fact]
        public async Task Yaml_Tostring_ReturnsNonEmptyString()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return type(tostring(Yaml.New())) .. '|len>0=' .. tostring(#tostring(Yaml.New()) > 0)");
            r.String.ShouldBe("string|len>0=true");
        }

        [Fact]
        public async Task Yaml_Dispose_CanBeCalledExplicitly()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local y = Yaml.New()
                local first = y:Dispose()
                local second = y:Dispose()
                return tostring(first) .. '|' .. tostring(second)
            ");
            r.String.ShouldBe("nil|nil");
        }

        [Fact]
        public async Task Yaml_New_CalledOnInstance_ReturnsNewInstance()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local a = Yaml.New()
                local b = a:New()
                local s = b:Encode('hello')
                return tostring(b:Decode(s) == 'hello')
            ");
            r.String.ShouldBe("true");
        }

        // Basic type round-trips
        [Fact]
        public async Task Yaml_Nil_RoundTrips()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local y = Yaml.New()
                return tostring(y:Decode(y:Encode(nil)) == nil)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Yaml_BooleanTrue_RoundTrips()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local y = Yaml.New()
                return tostring(y:Decode(y:Encode(true)) == true)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Yaml_BooleanFalse_RoundTrips()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local y = Yaml.New()
                return tostring(y:Decode(y:Encode(false)) == false)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Yaml_Integer_RoundTrips()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local y = Yaml.New()
                local v = y:Decode(y:Encode(42))
                return tostring(v) .. '|' .. tostring(math.type(v))
            ");
            r.String.ShouldBe("42|integer");
        }

        [Fact]
        public async Task Yaml_NegativeInteger_RoundTrips()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local y = Yaml.New()
                return tostring(y:Decode(y:Encode(-1000)) == -1000)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Yaml_Float_RoundTrips()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local y = Yaml.New()
                local v = y:Decode(y:Encode(3.14))
                return tostring(math.type(v)) .. '|diff<1e-10=' .. tostring(math.abs(v - 3.14) < 1e-10)
            ");
            r.String.ShouldBe("float|diff<1e-10=true");
        }

        [Fact]
        public async Task Yaml_String_RoundTrips()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local y = Yaml.New()
                return tostring(y:Decode(y:Encode('hello')) == 'hello')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Yaml_StringWithSpecialChars_RoundTrips()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local y = Yaml.New()
                local s = 'line1\nline2\ttabbed'
                return tostring(y:Decode(y:Encode(s)) == s)
            ");
            r.String.ShouldBe("true");
        }

        // Table round-trips
        [Fact]
        public async Task Yaml_Encode_ProducesString()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local y = Yaml.New()
                local s = y:Encode({x=1, y='hello', z=true})
                return type(s) .. '|len>0=' .. tostring(#s > 0)
            ");
            r.String.ShouldBe("string|len>0=true");
        }

        [Fact]
        public async Task Yaml_Table_RoundTrips()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local y = Yaml.New()
                local t = y:Decode(y:Encode({x=1, y='hello', z=true}))
                return tostring(t.x) .. '|' .. tostring(t.y) .. '|' .. tostring(t.z)
            ");
            r.String.ShouldBe("1|hello|true");
        }

        [Fact]
        public async Task Yaml_Array_PreservesOrder()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local y = Yaml.New()
                local t = y:Decode(y:Encode({10, 20, 30}))
                return tostring(t[1]) .. '|' .. tostring(t[2]) .. '|' .. tostring(t[3])
            ");
            r.String.ShouldBe("10|20|30");
        }

        [Fact]
        public async Task Yaml_NestedTable_RoundTrips()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local y = Yaml.New()
                local orig = {a={b={c=42}}}
                local t = y:Decode(y:Encode(orig))
                return tostring(t.a.b.c == 42)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Yaml_AllBasicTypes_RoundTrip()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local y = Yaml.New()
                local orig = {
                    s   = 'hello',
                    n   = 42,
                    f   = 3.14,
                    bt  = true,
                    bf  = false,
                    arr = {1, 2, 3},
                    obj = {nested = 'value'},
                }
                local t = y:Decode(y:Encode(orig))
                return table.concat({tostring(t.s), tostring(t.n), tostring(t.f), tostring(t.bt), tostring(t.bf),
                    #t.arr, tostring(t.arr[2]), tostring(t.obj.nested)}, '|')
            ");
            r.String.ShouldBe("hello|42|3.14|true|false|3|2|value");
        }

        [Fact]
        public async Task Yaml_InstanceReuse_MultipleCalls()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local y = Yaml.New()
                local s1 = y:Encode({a=1})
                local s2 = y:Encode({b=2})
                local t1 = y:Decode(s1)
                local t2 = y:Decode(s2)
                return tostring(t1.a) .. '|' .. tostring(t2.b) .. '|' .. tostring(t1.b) .. '|' .. tostring(t2.a)
            ");
            r.String.ShouldBe("1|2|nil|nil");
        }

        // YAML-specific decode
        [Fact]
        public async Task Yaml_Decode_BlockStyle_String()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local y = Yaml.New()
                local t = y:Decode('key: value')
                return tostring(t.key == 'value')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Yaml_Decode_Sequence_FromBlockStyle()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local y = Yaml.New()
                local t = y:Decode('- 1\n- 2\n- 3\n')
                return tostring(t[1]) .. '|' .. tostring(t[2]) .. '|' .. tostring(t[3])
            ");
            r.String.ShouldBe("1|2|3");
        }

        [Fact]
        public async Task Yaml_Decode_NullScalar_BecomesNil()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local y = Yaml.New()
                local t = y:Decode('v: null')
                return tostring(t.v == nil)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Yaml_Decode_BoolScalars_Coerced()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local y = Yaml.New()
                local t = y:Decode('a: true\nb: false\nc: yes\nd: no\n')
                return tostring(t.a) .. '|' .. tostring(t.b) .. '|' .. tostring(t.c) .. '|' .. tostring(t.d)
            ");
            r.String.ShouldBe("true|false|true|false");
        }

        [Fact]
        public async Task Yaml_Decode_IntegerScalar_BecomesInteger()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local y = Yaml.New()
                local t = y:Decode('n: 99')
                return tostring(t.n) .. '|' .. tostring(math.type(t.n))
            ");
            r.String.ShouldBe("99|integer");
        }

        [Fact]
        public async Task Yaml_Decode_FloatScalar_BecomesFloat()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local y = Yaml.New()
                local t = y:Decode('f: 1.5')
                return tostring(math.type(t.f)) .. '|' .. tostring(t.f)
            ");
            r.String.ShouldBe("float|1.5");
        }

        // Pretty / block style
        [Fact]
        public async Task Yaml_PrettyNew_ProducesBlockStyle()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local y = Yaml.New(true)
                local s = y:Encode({a=1, b=2})
                return tostring(s:find('\n') ~= nil)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Yaml_PrettyEncoded_DecodesCorrectly()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local yp = Yaml.New(true)
                local yf = Yaml.New()
                local t = yf:Decode(yp:Encode({x=10, y=20}))
                return tostring(t.x) .. '|' .. tostring(t.y)
            ");
            r.String.ShouldBe("10|20");
        }

        // Toml
        // All operations require an instance (Toml.New() or Toml.New()).
        // Toml.New(true) selects indented output; Toml.New() defaults to compact.
        // Encode requires a table (TOML always has a root mapping).
        // Decode returns nil, errmsg on parse failure.
        [Fact]
        public async Task Toml_New_ReturnsUserdata()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return type(Toml.New())");
            r.String.ShouldBe("userdata");
        }

        [Fact]
        public async Task Toml_Tostring_ReturnsNonEmptyString()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return type(tostring(Toml.New())) .. '|len>0=' .. tostring(#tostring(Toml.New()) > 0)");
            r.String.ShouldBe("string|len>0=true");
        }

        [Fact]
        public async Task Toml_Dispose_CanBeCalledExplicitly()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = Toml.New()
                local first = t:Dispose()
                local second = t:Dispose()
                return tostring(first) .. '|' .. tostring(second)
            ");
            r.String.ShouldBe("nil|nil");
        }

        [Fact]
        public async Task Toml_New_CalledOnInstance_ReturnsNewInstance()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local a = Toml.New()
                local b = a:New()
                local s = b:Encode({x='hello'})
                return tostring(b:Decode(s).x == 'hello')
            ");
            r.String.ShouldBe("true");
        }

        // Basic type round-trips
        [Fact]
        public async Task Toml_Boolean_RoundTrips()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = Toml.New()
                local v = t:Decode(t:Encode({a=true, b=false}))
                return tostring(v.a) .. '|' .. tostring(v.b)
            ");
            r.String.ShouldBe("true|false");
        }

        [Fact]
        public async Task Toml_Integer_RoundTrips()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = Toml.New()
                local v = t:Decode(t:Encode({n=42}))
                return tostring(v.n) .. '|' .. tostring(math.type(v.n))
            ");
            r.String.ShouldBe("42|integer");
        }

        [Fact]
        public async Task Toml_NegativeInteger_RoundTrips()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = Toml.New()
                return tostring(t:Decode(t:Encode({n=-1000})).n == -1000)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Toml_Float_RoundTrips()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = Toml.New()
                local v = t:Decode(t:Encode({f=3.14}))
                return tostring(math.type(v.f)) .. '|diff<1e-10=' .. tostring(math.abs(v.f - 3.14) < 1e-10)
            ");
            r.String.ShouldBe("float|diff<1e-10=true");
        }

        [Fact]
        public async Task Toml_String_RoundTrips()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = Toml.New()
                return tostring(t:Decode(t:Encode({s='hello'})).s == 'hello')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Toml_StringWithSpecialChars_RoundTrips()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = Toml.New()
                local s = 'line1\nline2\ttabbed'
                return tostring(t:Decode(t:Encode({s=s})).s == s)
            ");
            r.String.ShouldBe("true");
        }

        // Table round-trips
        [Fact]
        public async Task Toml_FlatTable_RoundTrips()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = Toml.New()
                local v = t:Decode(t:Encode({x=1, y='hello', z=true}))
                return tostring(v.x) .. '|' .. tostring(v.y) .. '|' .. tostring(v.z)
            ");
            r.String.ShouldBe("1|hello|true");
        }

        [Fact]
        public async Task Toml_NestedTable_RoundTrips()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = Toml.New()
                local orig = {database={host='localhost', port=5432}}
                local v = t:Decode(t:Encode(orig))
                return tostring(v.database.host) .. '|' .. tostring(v.database.port)
            ");
            r.String.ShouldBe("localhost|5432");
        }

        [Fact]
        public async Task Toml_Array_RoundTrips()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = Toml.New()
                local v = t:Decode(t:Encode({tags={1,2,3}}))
                return tostring(v.tags[1]) .. '|' .. tostring(v.tags[2]) .. '|' .. tostring(v.tags[3])
            ");
            r.String.ShouldBe("1|2|3");
        }

        [Fact]
        public async Task Toml_AllBasicTypes_RoundTrip()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = Toml.New()
                local orig = {
                    s  = 'hello',
                    n  = 42,
                    f  = 3.14,
                    bt = true,
                    bf = false,
                }
                local v = t:Decode(t:Encode(orig))
                return tostring(v.s) .. '|' .. tostring(v.n) .. '|' .. tostring(v.f) .. '|' .. tostring(v.bt) .. '|' .. tostring(v.bf)
            ");
            r.String.ShouldBe("hello|42|3.14|true|false");
        }

        [Fact]
        public async Task Toml_InstanceReuse_MultipleCalls()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = Toml.New()
                local s1 = t:Encode({a=1})
                local s2 = t:Encode({b=2})
                local v1 = t:Decode(s1)
                local v2 = t:Decode(s2)
                return tostring(v1.a) .. '|' .. tostring(v2.b) .. '|' .. tostring(v1.b) .. '|' .. tostring(v2.a)
            ");
            r.String.ShouldBe("1|2|nil|nil");
        }

        // TOML-specific decode
        [Fact]
        public async Task Toml_Decode_HandwrittenString()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = Toml.New()
                local v = t:Decode('host = ""localhost""\nport = 5432\n')
                return tostring(v.host) .. '|' .. tostring(v.port)
            ");
            r.String.ShouldBe("localhost|5432");
        }

        [Fact]
        public async Task Toml_Decode_BooleanScalars()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = Toml.New()
                local v = t:Decode('a = true\nb = false\n')
                return tostring(v.a) .. '|' .. tostring(v.b)
            ");
            r.String.ShouldBe("true|false");
        }

        [Fact]
        public async Task Toml_Decode_SectionHeader()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = Toml.New()
                local v = t:Decode('[database]\nhost = ""localhost""\nport = 5432\n')
                return tostring(v.database.host) .. '|' .. tostring(v.database.port)
            ");
            r.String.ShouldBe("localhost|5432");
        }

        [Fact]
        public async Task Toml_Decode_InvalidToml_ReturnsNilAndError()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = Toml.New()
                local v, err = t:Decode('this is not valid toml !!!@#$')
                return tostring(v) .. '|' .. type(err) .. '|len>0=' .. tostring(type(err) == 'string' and #err > 0)
            ");
            r.String.ShouldBe("nil|string|len>0=true");
        }

        // Indented output
        [Fact]
        public async Task Toml_PrettyNew_ProducesNewlines()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = Toml.New(true)
                local s = t:Encode({a=1, b=2})
                return tostring(s:find('\n') ~= nil)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Toml_PrettyEncoded_DecodesCorrectly()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local tp = Toml.New(true)
                local tf = Toml.New()
                local v = tf:Decode(tp:Encode({x=10, y=20}))
                return tostring(v.x) .. '|' .. tostring(v.y)
            ");
            r.String.ShouldBe("10|20");
        }

        // Toml encoder
        [Fact]
        public async Task Toml_RoundTrip_NestedSections_ArraysOfTables_EmptyTable()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local toml = Toml.New()
                local src = {
                    app   = { sub = { k = 1, deep = { x = 'y' } } },
                    list  = { { a = 1 }, { a = 2 } },
                    empty = {},
                }
                local s = toml:Encode(src)
                local t, err = toml:Decode(s)
                if not t then return 'decode failed: ' .. tostring(err) .. '\n' .. s end
                return tostring(t.app.sub.k) .. '|' .. tostring(t.app.sub.deep.x) .. '|' .. tostring(t.list[2].a) .. '|'
                    .. type(t.empty) .. '|' .. tostring(next(t.empty)) .. '|' .. tostring(t['app.sub'])
            ");
            r.String.ShouldBe("1|y|2|table|nil|nil");
        }

        [Fact]
        public async Task Toml_NestedHeader_QuotesEachSegmentSeparately()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local toml = Toml.New()
                local s = toml:Encode({ ['my key'] = { sub = { k = 1 } } })
                local t = toml:Decode(s)
                return 'headerFound=' .. tostring(s:find('[""my key"".sub]', 1, true) ~= nil) .. '|' .. tostring(t['my key'].sub.k)
            ");
            r.String.ShouldBe("headerFound=true|1");
        }

        [Fact]
        public async Task Toml_ArrayOfTablesInsideSection_RoundTrips()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(DeepEq + @"
                local toml = Toml.New()
                local src = {
                    app = {
                        name  = 'kitsune',
                        items = { { id = 1, tags = { 'a', 'b' } }, { id = 2, opts = { on = true } } },
                    },
                }
                local s = toml:Encode(src)
                local t = toml:Decode(s)
                return 'headerFound=' .. tostring(s:find('[[app.items]]', 1, true) ~= nil) .. '|deq=' .. tostring(deq(src, t))
            ");
            r.String.ShouldBe("headerFound=true|deq=true");
        }

        [Fact]
        public async Task Toml_ScalarArrayNextToSection_StaysAtItsLevel()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(DeepEq + @"
                local toml = Toml.New()
                local src = { a = { x = 1 }, b = { 1, 2, 3 }, c = { d = { 'p', 'q' } } }
                local t = toml:Decode(toml:Encode(src))
                return tostring(deq(src, t))
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Toml_Pretty_DecodesToSameDataAsCompact()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(DeepEq + @"
                local src = {
                    title = 'x',
                    app   = { name = 'kitsune', sub = { k = 1, deep = { x = 'y' } } },
                    list  = { { a = 1 }, { a = 2, inner = { z = 3 } } },
                    empty = {},
                }
                local compact = Toml.New():Encode(src)
                local pretty  = Toml.New(true):Encode(src)
                local tc = Toml.New():Decode(compact)
                local tp, err = Toml.New():Decode(pretty)
                if not tp then return 'pretty decode failed: ' .. tostring(err) .. '\n' .. pretty end
                return 'pretty~=compact=' .. tostring(pretty ~= compact) .. '|indented=' .. tostring(pretty:find('\n  ', 1, true) ~= nil)
                    .. '|deq(tc,tp)=' .. tostring(deq(tc, tp)) .. '|deq(src,tp)=' .. tostring(deq(src, tp))
            ");
            r.String.ShouldBe("pretty~=compact=true|indented=true|deq(tc,tp)=true|deq(src,tp)=true");
        }

        [Fact]
        public async Task Toml_Compact_HasNoIndentation()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Toml.New():Encode({ app = { sub = { k = 1 } } })
                return s
            ");
            r.String.ShouldBe("[app]\n[app.sub]\nk = 1\n");
        }

        // Ini
        // All operations require an instance (Ini.New() or Ini.New()).
        // Decode returns a two-level table: { [section] = { [key] = value } }.
        // Keys before any section header land in the "__global" pseudo-section.
        // Encode accepts the same two-level structure.
        [Fact]
        public async Task Ini_New_ReturnsUserdata()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return type(Ini.New())");
            r.String.ShouldBe("userdata");
        }

        [Fact]
        public async Task Ini_Tostring_ReturnsNonEmptyString()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return type(tostring(Ini.New())) .. '|len>0=' .. tostring(#tostring(Ini.New()) > 0)");
            r.String.ShouldBe("string|len>0=true");
        }

        [Fact]
        public async Task Ini_Dispose_CanBeCalledExplicitly()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local i = Ini.New()
                local first = i:Dispose()
                local second = i:Dispose()
                return tostring(first) .. '|' .. tostring(second)
            ");
            r.String.ShouldBe("nil|nil");
        }

        [Fact]
        public async Task Ini_New_CalledOnInstance_ReturnsNewInstance()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local a = Ini.New()
                local b = a:New()
                local s = b:Encode({sec={k='v'}})
                return tostring(b:Decode(s).sec.k == 'v')
            ");
            r.String.ShouldBe("true");
        }

        // Decode
        [Fact]
        public async Task Ini_Decode_SimpleSection_ReturnsTable()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local i = Ini.New()
                local t = i:Decode('[db]\nhost=localhost\nport=5432\n')
                return tostring(t.db.host) .. '|' .. tostring(t.db.port)
            ");
            r.String.ShouldBe("localhost|5432");
        }

        [Fact]
        public async Task Ini_Decode_GlobalKeys_LandInGlobalSection()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local i = Ini.New()
                local t = i:Decode('version=1\nname=app\n')
                return tostring(t.__global.version) .. '|' .. tostring(t.__global.name)
            ");
            r.String.ShouldBe("1|app");
        }

        [Fact]
        public async Task Ini_Decode_CommentsIgnored()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local i = Ini.New()
                local t = i:Decode('; comment\n[sec]\n# also comment\nkey=val\n')
                return tostring(t.sec.key == 'val')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Ini_Decode_InlineComment_Stripped()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local i = Ini.New()
                local t = i:Decode('[s]\nkey=value ; this is a comment\n')
                return tostring(t.s.key == 'value')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Ini_Decode_QuotedValue_StripsQuotes()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local i = Ini.New()
                local t = i:Decode('[s]\nkey=""hello world""\n')
                return tostring(t.s.key == 'hello world')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Ini_Decode_ColonSeparator_Supported()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local i = Ini.New()
                local t = i:Decode('[s]\nkey: value\n')
                return tostring(t.s.key == 'value')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Ini_Decode_MultipleSections()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local i = Ini.New()
                local t = i:Decode('[a]\nx=1\n[b]\ny=2\n')
                return tostring(t.a.x) .. '|' .. tostring(t.b.y)
            ");
            r.String.ShouldBe("1|2");
        }

        [Fact]
        public async Task Ini_Decode_EmptyLinesIgnored()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local i = Ini.New()
                local t = i:Decode('\n[s]\n\nkey=val\n\n')
                return tostring(t.s.key == 'val')
            ");
            r.String.ShouldBe("true");
        }

        // Encode
        [Fact]
        public async Task Ini_Encode_ProducesString()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local i = Ini.New()
                local s = i:Encode({server={host='localhost', port=5432}})
                return type(s) .. '|len>0=' .. tostring(#s > 0)
            ");
            r.String.ShouldBe("string|len>0=true");
        }

        [Fact]
        public async Task Ini_Encode_SectionHeader_Present()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local i = Ini.New()
                local s = i:Encode({mySection={key='val'}})
                return tostring(s:find('%[mySection%]') ~= nil)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Ini_Encode_Boolean_AsString()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local i = Ini.New()
                local t = i:Decode(i:Encode({s={a=true, b=false}}))
                return tostring(t.s.a) .. '|' .. tostring(t.s.b)
            ");
            r.String.ShouldBe("true|false");
        }

        [Fact]
        public async Task Ini_Encode_Integer_AsString()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local i = Ini.New()
                local t = i:Decode(i:Encode({s={n=42}}))
                return tostring(t.s.n == '42')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Ini_InstanceReuse_MultipleCalls()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local i = Ini.New()
                local s1 = i:Encode({a={x='1'}})
                local s2 = i:Encode({b={y='2'}})
                local t1 = i:Decode(s1)
                local t2 = i:Decode(s2)
                return tostring(t1.a.x) .. '|' .. tostring(t2.b.y) .. '|' .. tostring(t1.b) .. '|' .. tostring(t2.a)
            ");
            r.String.ShouldBe("1|2|nil|nil");
        }

        // Round-trip
        [Fact]
        public async Task Ini_RoundTrip_StringValues()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local i = Ini.New()
                local orig = {server={host='localhost', mode='production'}}
                local t = i:Decode(i:Encode(orig))
                return tostring(t.server.host) .. '|' .. tostring(t.server.mode)
            ");
            r.String.ShouldBe("localhost|production");
        }

        [Fact]
        public async Task Ini_RoundTrip_MultipleSections()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local i = Ini.New()
                local orig = {db={host='db.local'}, app={name='myapp'}}
                local t = i:Decode(i:Encode(orig))
                return tostring(t.db.host) .. '|' .. tostring(t.app.name)
            ");
            r.String.ShouldBe("db.local|myapp");
        }

        // AliveToken
        [Fact]
        public async Task AliveToken_New_ReturnsUserdata()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return type(AliveToken.New())");
            r.String.ShouldBe("userdata");
        }

        [Fact]
        public async Task AliveToken_IsAlive_ReturnsTrueOnNew()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return tostring(AliveToken.New():IsAlive())");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task AliveToken_IsAlive_ReturnsFalseAfterDispose()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = AliveToken.New()
                t:Dispose()
                return tostring(t:IsAlive())
            ");
            r.String.ShouldBe("false");
        }

        [Fact]
        public async Task AliveToken_Dispose_IsIdempotent()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = AliveToken.New()
                t:Dispose()
                t:Dispose()
                return tostring(t:IsAlive())
            ");
            r.String.ShouldBe("false");
        }

        [Fact]
        public async Task AliveToken_ErrorIfDead_DoesNotErrorWhenAlive()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = AliveToken.New()
                t:ErrorIfDead()
                return 'ok'
            ");
            r.String.ShouldBe("ok");
        }

        [Fact]
        public async Task AliveToken_ErrorIfDead_ErrorsWhenDisposed()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = AliveToken.New()
                t:Dispose()
                local ok, err = pcall(function() t:ErrorIfDead() end)
                return tostring(ok) .. '|' .. tostring(err ~= nil)
            ");
            r.String.ShouldBe("false|true");
        }

        [Fact]
        public async Task AliveToken_ErrorIfDead_DefaultMessage()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = AliveToken.New()
                t:Dispose()
                local ok, err = pcall(function() t:ErrorIfDead() end)
                return tostring(err:find('Cancellation token was cancelled') ~= nil)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task AliveToken_ErrorIfDead_CustomMessage()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = AliveToken.New()
                t:Dispose()
                local ok, err = pcall(function() t:ErrorIfDead('my custom msg') end)
                return tostring(err:find('my custom msg') ~= nil)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task AliveToken_Tostring_AliveContainsAlive()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                return tostring(AliveToken.New())
            ");

            r.String!.ShouldContain("alive");
        }

        [Fact]
        public async Task AliveToken_Tostring_DisposedContainsDisposed()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = AliveToken.New()
                t:Dispose()
                return tostring(t)
            ");

            r.String!.ShouldContain("disposed");
        }

        [Fact]
        public async Task AliveToken_SharedAcrossReferences_DisposeThroughOneAffectsOther()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t1 = AliveToken.New()
                local t2 = t1
                t1:Dispose()
                return tostring(t2:IsAlive())
            ");

            r.String.ShouldBe("false");
        }

        [Fact]
        public async Task AliveToken_UsedAsLoopGuard_ExitsWhenDisposed()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local token = AliveToken.New()
                local count = 0
                for i = 1, 10 do
                    if not token:IsAlive() then break end
                    count = count + 1
                    if i == 3 then token:Dispose() end
                end
                return tostring(count)
            ");
            r.String.ShouldBe("3");
        }

        [Fact]
        public async Task AliveToken_Timeout_ZeroMs_MeansNoTimeout()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = AliveToken.New(0)
                return tostring(t:IsAlive())
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task AliveToken_Timeout_LargeMs_StillAlive()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = AliveToken.New(60000)
                return tostring(t:IsAlive())
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task AliveToken_Timeout_1Ms_ExpiresAfterSleep()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = AliveToken.New(1)
                Sleep(50)
                return tostring(t:IsAlive())
            ");
            r.String.ShouldBe("false");
        }

        [Fact]
        public async Task AliveToken_Timeout_ErrorIfDead_ErrorsAfterExpiry()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = AliveToken.New(1)
                Sleep(50)
                local ok, err = pcall(function() t:ErrorIfDead() end)
                return tostring(ok) .. '|' .. tostring(err ~= nil)
            ");
            r.String.ShouldBe("false|true");
        }

        [Fact]
        public async Task AliveToken_Timeout_ToStringContainsRemaining()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = AliveToken.New(60000)
                local s = tostring(t)
                return tostring(s:find('remaining') ~= nil)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task AliveToken_Timeout_ToStringDisposedAfterExpiry()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = AliveToken.New(1)
                Sleep(50)
                return tostring(t)
            ");
            r.String!.ShouldContain("disposed");
        }

        [Fact]
        public async Task AliveToken_Timeout_NoArg_StillWorks()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = AliveToken.New()
                Sleep(50)
                return tostring(t:IsAlive())
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task AliveToken_Link_ChildAliveWhenParentAlive()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local parent = AliveToken.New()
                local child  = AliveToken.New()
                child:Link(parent)
                return tostring(child:IsAlive())
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task AliveToken_Link_ChildDiesWhenParentDisposed()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local parent = AliveToken.New()
                local child  = AliveToken.New()
                child:Link(parent)
                parent:Dispose()
                return tostring(child:IsAlive())
            ");
            r.String.ShouldBe("false");
        }

        [Fact]
        public async Task AliveToken_Link_AnyDisposedParentKillsChild()
        {
            // Disposing ANY linked parent kills the child
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local p1 = AliveToken.New()
                local p2 = AliveToken.New()
                local child = AliveToken.New()
                child:Link(p1, p2)
                p1:Dispose()
                return tostring(child:IsAlive())
            ");
            r.String.ShouldBe("false");
        }

        [Fact]
        public async Task AliveToken_Link_ChildDeadDoesNotRevive()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local parent = AliveToken.New()
                local child  = AliveToken.New()
                child:Link(parent)
                parent:Dispose()
                child:IsAlive()  -- tick to propagate
                local liveParent = AliveToken.New()
                child:Link(liveParent)
                return tostring(child:IsAlive()) .. '|' .. tostring(liveParent:IsAlive())
            ");
            r.String.ShouldBe("false|true");
        }

        [Fact]
        public async Task AliveToken_Link_ChainPropagates()
        {
            // grandparent -> parent -> child: disposing grandparent kills child
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local gp     = AliveToken.New()
                local parent = AliveToken.New()
                local child  = AliveToken.New()
                parent:Link(gp)
                child:Link(parent)
                gp:Dispose()
                return tostring(child:IsAlive())
            ");
            r.String.ShouldBe("false");
        }

        [Fact]
        public async Task AliveToken_Link_MultipleParentsAllAliveKeepsChild()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local p1 = AliveToken.New()
                local p2 = AliveToken.New()
                local p3 = AliveToken.New()
                local child = AliveToken.New()
                child:Link(p1, p2, p3)
                return tostring(child:IsAlive())
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task AliveToken_Link_IncrementalLinkCalls()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local p1 = AliveToken.New()
                local p2 = AliveToken.New()
                local child = AliveToken.New()
                child:Link(p1)
                child:Link(p2)
                p2:Dispose()
                return tostring(child:IsAlive())
            ");
            r.String.ShouldBe("false");
        }

        [Fact]
        public async Task AliveToken_Link_ParentWithTimeoutPropagates()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local parent = AliveToken.New(1)
                local child  = AliveToken.New()
                child:Link(parent)
                Sleep(50)
                return tostring(child:IsAlive())
            ");
            r.String.ShouldBe("false");
        }

        // Sleep + AliveToken
        // A sleep that never wakes would hang, so a generous await timeout is the check;
        // tight millisecond limits fail on loaded machines.
        [Fact]
        public async Task Sleep_WithToken_ReturnsWhenTokenDisposed()
        {
            using KitsuneEngine engine = new();
            await engine.ExecuteStringAsync(@"
                local token = AliveToken.New(50)
                Sleep(token)
            ").WaitAsync(TimeSpan.FromSeconds(10));
        }

        [Fact]
        public async Task Sleep_WithToken_AlreadyDeadReturnsImmediately()
        {
            using KitsuneEngine engine = new();
            await engine.ExecuteStringAsync(@"
                local token = AliveToken.New()
                token:Dispose()
                Sleep(token)
            ").WaitAsync(TimeSpan.FromSeconds(10));
        }

        [Fact]
        public async Task Sleep_WithTokenAndMs_WakesOnDeadlineWhenTokenLives()
        {
            using KitsuneEngine engine = new();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            await engine.ExecuteStringAsync(@"
                local token = AliveToken.New()
                Sleep(token, 50)
            ").WaitAsync(TimeSpan.FromSeconds(10));
            sw.Stop();

            // The token stayed alive, so only the 50 ms deadline can have woken it.
            sw.ElapsedMilliseconds.ShouldBeGreaterThanOrEqualTo(40);
        }

        [Fact]
        public async Task Sleep_WithTokenAndMs_WakesOnTokenBeforeDeadline()
        {
            using KitsuneEngine engine = new();
            await engine.ExecuteStringAsync(@"_token = AliveToken.New()");

            // The 60 s deadline cannot fire within the 10 s await, so only the token can wake it.
            var sleepTask = engine.ExecuteStringAsync(@"
                Sleep(_token, 60000)
            ");

            // Lets the sleep start first; disposing earlier would also end it, just without sleeping.
            await Task.Delay(30);
            await engine.ExecuteStringAsync(@"_token:Dispose()");
            await sleepTask.WaitAsync(TimeSpan.FromSeconds(10));
        }

        // UInt
        [Fact]
        public async Task UInt_Zero_IsUserdata()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return type(UInt.Zero())");
            r.String.ShouldBe("userdata");
        }

        [Fact]
        public async Task UInt_FromString_BasicValue()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return tostring(UInt.FromString('42'))");
            r.String.ShouldBe("42");
        }

        [Fact]
        public async Task UInt_FromString_InvalidReturnsNil()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return tostring(UInt.FromString('abc') == nil)");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task UInt_FromString_NegativeReturnsNil()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return tostring(UInt.FromString('-1') == nil)");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task UInt_FromNumber_Basic()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return tostring(UInt.FromNumber(100))");
            r.String.ShouldBe("100");
        }

        [Fact]
        public async Task UInt_FromNumber_NegativeReturnsNil()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return tostring(UInt.FromNumber(-1) == nil)");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task UInt_FromUnsigned_ReinterpretsSignedBits()
        {
            using KitsuneEngine engine = new();

            // -1 as int64 == 0xFFFFFFFFFFFFFFFF as uint64 == 18446744073709551615
            LuaValue r = await engine.ExecuteStringAsync("return tostring(UInt.FromUnsigned(-1))");
            r.String.ShouldBe("18446744073709551615");
        }

        [Fact]
        public async Task UInt_ToUnsigned_ReinterpretsUintBits()
        {
            using KitsuneEngine engine = new();

            // MaxUInt64 reinterpreted as signed int64 == -1
            LuaValue r = await engine.ExecuteStringAsync(@"
                local u = UInt.FromString('18446744073709551615')
                return tostring(u:ToUnsigned() == -1)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task UInt_ToInteger_TruncatesToSignedRange()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local u = UInt.FromString('42')
                return tostring(u:ToInteger() == 42)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task UInt_ToNumber_LossyDouble()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local u = UInt.FromString('1000')
                return tostring(math.type(u:ToNumber())) .. '|' .. tostring(u:ToNumber())
            ");
            r.String.ShouldBe("float|1000.0");
        }

        [Fact]
        public async Task UInt_IsZero_TrueForZero()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return tostring(UInt.Zero():IsZero())");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task UInt_IsZero_FalseForNonZero()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return tostring(UInt.FromString('1'):IsZero())");
            r.String.ShouldBe("false");
        }

        [Fact]
        public async Task UInt_Arithmetic_Add()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local a = UInt.FromString('10')
                local b = UInt.FromString('32')
                return tostring(a + b)
            ");
            r.String.ShouldBe("42");
        }

        [Fact]
        public async Task UInt_Arithmetic_Sub()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local a = UInt.FromString('100')
                local b = UInt.FromString('58')
                return tostring(a - b)
            ");
            r.String.ShouldBe("42");
        }

        [Fact]
        public async Task UInt_Arithmetic_Mul()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local a = UInt.FromString('6')
                local b = UInt.FromString('7')
                return tostring(a * b)
            ");
            r.String.ShouldBe("42");
        }

        [Fact]
        public async Task UInt_Arithmetic_Div()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local a = UInt.FromString('84')
                local b = UInt.FromString('2')
                return tostring(a / b)
            ");
            r.String.ShouldBe("42");
        }

        [Fact]
        public async Task UInt_MulMethod_MultipliesAndAcceptsCoercibleOperands()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local U = UInt.FromString
                return tostring(U('6'):Mul(U('7')))
                    .. '|' .. tostring(U('3'):Mul('5'))
                    .. '|' .. tostring(U('10'):Mul(3))
                    .. '|' .. tostring(U('5'):Mul(UInt.Zero()))
            ");
            r.String.ShouldBe("42|15|30|0");
        }

        [Fact]
        public async Task UInt_MulMethod_WrapsModuloTwoToThe64()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local U = UInt.FromString
                return tostring(U('18446744073709551615'):Mul(U('2')))
                    .. '|' .. tostring(U('4294967296'):Mul(U('4294967296')))
                    .. '|' .. tostring(U('9223372036854775808'):Mul(2))
            ");
            r.String.ShouldBe("18446744073709551614|0|0");
        }

        [Fact]
        public async Task UInt_MulMethod_UnparsableOperand_Throws()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local U = UInt.FromString
                local _, e1 = pcall(function() return U('1'):Mul('abc') end)
                local _, e2 = pcall(function() return U('1'):Mul({}) end)
                return tostring(e1):match('UInt: cannot multiply incompatible types')
                    .. '|' .. tostring(e2):match('UInt: cannot multiply incompatible types')
            ");
            r.String.ShouldBe("UInt: cannot multiply incompatible types|UInt: cannot multiply incompatible types");
        }

        [Fact]
        public async Task UInt_DivMethod_TruncatesTowardZero()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local U = UInt.FromString
                return tostring(U('100'):Div(U('7')))
                    .. '|' .. tostring(U('1'):Div(U('2')))
                    .. '|' .. tostring(U('100'):Div('3'))
                    .. '|' .. tostring(U('100'):Div(2.0))
            ");
            r.String.ShouldBe("14|0|33|50");
        }

        [Fact]
        public async Task UInt_DivMethod_TreatsValuesAboveInt64AsUnsigned()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local U = UInt.FromString
                return tostring(U('18446744073709551615'):Div(U('2')))
                    .. '|' .. tostring(U('18446744073709551615'):Div(U('18446744073709551615')))
            ");
            r.String.ShouldBe("9223372036854775807|1");
        }

        [Fact]
        public async Task UInt_DivMethod_ByZero_ThrowsWithMessage()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local _, err = pcall(function() return UInt.FromString('1'):Div(UInt.Zero()) end)
                return tostring(err):match('UInt: division by zero')
            ");
            r.String.ShouldBe("UInt: division by zero");
        }

        [Fact]
        public async Task UInt_DivMethod_NegativeFloatOperand_Throws()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local _, err = pcall(function() return UInt.FromString('1'):Div(-1.5) end)
                return tostring(err):match('UInt: cannot divide incompatible types')
            ");
            r.String.ShouldBe("UInt: cannot divide incompatible types");
        }

        [Fact]
        public async Task UInt_Arithmetic_Mod()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local a = UInt.FromString('100')
                local b = UInt.FromString('58')
                return tostring(a % b)
            ");
            r.String.ShouldBe("42");
        }

        [Fact]
        public async Task UInt_Arithmetic_DivByZero_Errors()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local ok, err = pcall(function()
                    return UInt.FromString('1') / UInt.Zero()
                end)
                return tostring(not ok)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task UInt_Arithmetic_WrapOnOverflow()
        {
            using KitsuneEngine engine = new();

            // UINT64_MAX + 1 wraps to 0
            LuaValue r = await engine.ExecuteStringAsync(@"
                local max = UInt.FromString('18446744073709551615')
                local one = UInt.FromString('1')
                return tostring((max + one):IsZero())
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task UInt_Arithmetic_WrapOnUnderflow()
        {
            using KitsuneEngine engine = new();

            // 0 - 1 wraps to UINT64_MAX
            LuaValue r = await engine.ExecuteStringAsync(@"
                local zero = UInt.Zero()
                local one  = UInt.FromString('1')
                return tostring(zero - one)
            ");
            r.String.ShouldBe("18446744073709551615");
        }

        [Fact]
        public async Task UInt_Bitwise_And()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local a = UInt.FromString('15')  -- 0b1111
                local b = UInt.FromString('6')   -- 0b0110
                return tostring(a & b)           -- 0b0110 = 6
            ");
            r.String.ShouldBe("6");
        }

        [Fact]
        public async Task UInt_Bitwise_Or()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local a = UInt.FromString('9')   -- 0b1001
                local b = UInt.FromString('6')   -- 0b0110
                return tostring(a | b)           -- 0b1111 = 15
            ");
            r.String.ShouldBe("15");
        }

        [Fact]
        public async Task UInt_Bitwise_Xor()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local a = UInt.FromString('15')  -- 0b1111
                local b = UInt.FromString('9')   -- 0b1001
                return tostring(a ~ b)           -- 0b0110 = 6
            ");
            r.String.ShouldBe("6");
        }

        [Fact]
        public async Task UInt_Bitwise_Not()
        {
            using KitsuneEngine engine = new();

            // ~0 == UINT64_MAX
            LuaValue r = await engine.ExecuteStringAsync(@"
                return tostring(~UInt.Zero())
            ");
            r.String.ShouldBe("18446744073709551615");
        }

        [Fact]
        public async Task UInt_Bitwise_Shl()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local a = UInt.FromString('1')
                return tostring(a << UInt.FromString('4'))  -- 1 << 4 == 16
            ");
            r.String.ShouldBe("16");
        }

        [Fact]
        public async Task UInt_Bitwise_Shr()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local a = UInt.FromString('256')
                return tostring(a >> UInt.FromString('4'))  -- 256 >> 4 == 16
            ");
            r.String.ShouldBe("16");
        }

        [Fact]
        public async Task UInt_Comparison_Eq_SameValue()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local a = UInt.FromString('42')
                local b = UInt.FromString('42')
                return tostring(a == b)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task UInt_Comparison_Eq_DifferentValues()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                return tostring(UInt.FromString('1') == UInt.FromString('2'))
            ");
            r.String.ShouldBe("false");
        }

        [Fact]
        public async Task UInt_Comparison_Lt()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                return tostring(UInt.FromString('1') < UInt.FromString('2'))
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task UInt_Comparison_Le_Equal()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local a = UInt.FromString('5')
                return tostring(a <= a)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task UInt_MaxValue_RoundTrips_ThroughString()
        {
            using KitsuneEngine engine = new();

            // The binders rely on tostring() yielding a plain decimal string as well as ToString().
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = '18446744073709551615'
                local u = UInt.FromString(s)
                return u:ToString() .. '|' .. tostring(u)
            ");
            r.String.ShouldBe("18446744073709551615|18446744073709551615");
        }

        // UInt Bridge (C# <-> Lua)
        [Fact]
        public async Task UInt_Bridge_SmallValue_ReturnedAsLuaType()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return UInt.FromString('99')");
            r.Type.ShouldBe(LuaType.UInt);
            r.UInt64.ShouldBe(99UL);
        }

        [Fact]
        public async Task UInt_Bridge_MaxUInt64_PreservedAcrossBridge()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return UInt.FromString('18446744073709551615')");
            r.Type.ShouldBe(LuaType.UInt);
            r.UInt64.ShouldBe(ulong.MaxValue);
        }

        [Fact]
        public async Task UInt_Bridge_FromUInt64_PushesLuaUInt()
        {
            using KitsuneEngine engine = new();
            engine.SetVariable("u", LuaValue.FromUInt64(ulong.MaxValue));
            LuaValue r = await engine.ExecuteStringAsync("return tostring(u)");
            r.String.ShouldBe("18446744073709551615");
        }

        [Fact]
        public async Task UInt_Bridge_AsInt64_ReinterpretsMaxUInt()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return UInt.FromString('18446744073709551615')");
            r.AsInt64.ShouldBe(-1L);  // same bit pattern
        }

        [Fact]
        public async Task UInt_Bridge_AsDouble_ApproximatesLargeValue()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return UInt.FromString('1000')");
            r.AsDouble.ShouldBe(1000.0);
        }

        [Fact]
        public async Task UInt_Bridge_ToString_ShowsDecimalRepresentation()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return UInt.FromString('12345678901234567890')");
            r.Type.ShouldBe(LuaType.UInt);
            r.ToString().ShouldBe("12345678901234567890");
        }

        // UInt MsgPack round-trip
        [Fact]
        public async Task UInt_MsgPack_SmallUInt_RoundTripsAsInteger()
        {
            using KitsuneEngine engine = new();

            // Values <= INT64_MAX decode as plain integers
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m = MsgPack.New()
                local u = UInt.FromString('9223372036854775807')  -- INT64_MAX
                local v = m:Decode(m:Encode(u))
                return tostring(v == 9223372036854775807)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task UInt_MsgPack_LargeUInt_RoundTripsAsUInt()
        {
            using KitsuneEngine engine = new();

            // Values > INT64_MAX decode back as LuaUInt
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m = MsgPack.New()
                local u = UInt.FromString('18446744073709551615')
                local v = m:Decode(m:Encode(u))
                return type(v) .. '|' .. tostring(v)
            ");
            r.String.ShouldBe("userdata|18446744073709551615");
        }

        [Fact]
        public async Task UInt_MsgPack_EncodesAsUint64WireType()
        {
            using KitsuneEngine engine = new();

            // A Lua integer -1 encodes as a signed int64; a UInt UINT64_MAX must encode
            // as an unsigned uint64 (different wire bytes).
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m    = MsgPack.New()
                local neg  = m:Encode(-1)
                local umax = m:Encode(UInt.FromString('18446744073709551615'))
                return tostring(neg ~= umax)
            ");
            r.String.ShouldBe("true");
        }

        // UInt serializer coverage
        [Fact]
        public async Task UInt_Json_EncodesAsNumber()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local j = Json.New(false)
                return j:Encode({v = UInt.FromString('9999999999999999999')})
            ");
            r.String.ShouldBe("{\"v\":9999999999999999999}");
        }

        [Fact]
        public async Task UInt_Yaml_EncodesAsPlainScalar()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local y = Yaml.New()
                return y:Encode({v = UInt.FromString('42')})
            ");
            r.String.ShouldBe("{\"v\": 42}\n");
        }

        [Fact]
        public async Task UInt_Toml_EncodesAsInteger()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = Toml.New()
                return t:Encode({v = UInt.FromString('42')})
            ");
            r.String.ShouldBe("v = 42\n");
        }

        [Fact]
        public async Task UInt_Ini_EncodeScalar()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local i = Ini.New()
                return i:Encode({sec = {v = UInt.FromString('12345')}})
            ");
            r.String.ShouldBe("[sec]\nv = 12345\n\n");
        }

        // UInt Stream write/read
        [Fact]
        public async Task UInt_Stream_Write_Read_RoundTrips()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New()
                local u = UInt.FromString('18446744073709551615')
                Stream.Write(s, u)
                s:Seek(0)
                local v = Stream.ReadUInt64(s)
                return type(v) .. '|' .. tostring(v)
            ");
            r.String.ShouldBe("userdata|18446744073709551615");
        }

        [Fact]
        public async Task UInt_Stream_ReadUnsignedLong_LargeValue_ReturnsUInt()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New()
                Stream.Write(s, UInt.FromString('18446744073709551615'))
                s:Seek(0)
                local v = Stream.ReadUnsignedLong(s)
                return type(v) .. '|' .. tostring(v)
            ");
            r.String.ShouldBe("userdata|18446744073709551615");
        }

        [Fact]
        public async Task UInt_Stream_ReadUnsignedLong_SmallValue_ReturnsInteger()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New()
                Stream.WriteUnsignedLong(s, 42)
                s:Seek(0)
                local v = Stream.ReadUnsignedLong(s)
                return tostring(v) .. '|' .. tostring(math.type(v))
            ");
            r.String.ShouldBe("42|integer");
        }

        // Decimal serializer coverage
        [Fact]
        public async Task Decimal_Json_EncodesAsNumberInObject()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local j = Json.New(false)
                return j:Encode({v = Decimal.FromString('123.456')})
            ");
            r.String.ShouldBe("{\"v\":123.456}");
        }

        [Fact]
        public async Task Decimal_Yaml_EncodesAsQuotedScalar()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local y = Yaml.New()
                return y:Encode({v = Decimal.FromString('99.95')})
            ");
            r.String.ShouldBe("{\"v\": \"99.95\"}\n");
        }

        [Fact]
        public async Task Decimal_Toml_EncodesAsQuotedString()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t = Toml.New()
                return t:Encode({v = Decimal.FromString('1.23')})
            ");
            r.String.ShouldBe("v = \"1.23\"\n");
        }

        [Fact]
        public async Task Decimal_Ini_EncodeScalar()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local i = Ini.New()
                return i:Encode({sec = {price = Decimal.FromString('9.99')}})
            ");
            r.String.ShouldBe("[sec]\nprice = 9.99\n\n");
        }

        [Fact]
        public async Task Decimal_Stream_Write_Read_RoundTrips()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New()
                local d = Decimal.FromString('123.456')
                Stream.Write(s, d)
                s:Seek(0)
                local v = Stream.ReadDecimal(s)
                return tostring(tostring(v) == '123.456')
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Decimal_Stream_Write_NegativeValue_RoundTrips()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s = Stream.New()
                Stream.Write(s, Decimal.FromString('-99.01'))
                s:Seek(0)
                local v = Stream.ReadDecimal(s)
                return tostring(tostring(v) == '-99.01')
            ");
            r.String.ShouldBe("true");
        }

        // Identifier serializer coverage
        [Fact]
        public async Task Identifier_Json_EncodesAsString()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local j  = Json.New()
                local id = Identifier.FromString('00000000-0000-0000-0000-000000000001')
                local s  = j:Encode({id = id})
                return tostring(s:find('00000000%-0000%-0000%-0000%-000000000001') ~= nil)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Identifier_Yaml_EncodesAsString()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local y  = Yaml.New()
                local id = Identifier.FromString('00000000-0000-0000-0000-000000000002')
                local s  = y:Encode({id = id})
                return tostring(s:find('00000000%-0000%-0000%-0000%-000000000002') ~= nil)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Identifier_Toml_EncodesAsString()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t  = Toml.New()
                local id = Identifier.FromString('00000000-0000-0000-0000-000000000003')
                local s  = t:Encode({id = id})
                return tostring(s:find('00000000%-0000%-0000%-0000%-000000000003') ~= nil)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Identifier_Ini_EncodeScalar()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local i  = Ini.New()
                local id = Identifier.FromString('00000000-0000-0000-0000-000000000004')
                local s  = i:Encode({sec = {id = id}})
                return tostring(s:find('00000000%-0000%-0000%-0000%-000000000004') ~= nil)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Identifier_Stream_Write_Read_RoundTrips()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s  = Stream.New()
                local id = Identifier.FromString('aabbccdd-eeff-0011-2233-445566778899')
                Stream.Write(s, id)
                s:Seek(0)
                local id2 = Stream.ReadIdentifier(s)
                return tostring(tostring(id) == tostring(id2))
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Identifier_Stream_Write_ProducesExact16Bytes()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s  = Stream.New()
                local id = Identifier.NewUUID()
                Stream.Write(s, id)
                return tostring(s:len() == 16)
            ");
            r.String.ShouldBe("true");
        }

        // DateTime serializer coverage
        [Fact]
        public async Task DateTime_Json_EncodesAsIso8601String()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local j  = Json.New(false)
                local dt = DateTime.New(2024, 6, 15, 12, 0, 0, 0, 0)
                return j:Encode({ts = dt})
            ");
            r.String.ShouldBe("{\"ts\":\"2024-06-15T12:00:00.000Z\"}");
        }

        [Fact]
        public async Task DateTime_Yaml_EncodesAsString()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local y  = Yaml.New()
                local dt = DateTime.New(2024, 6, 15, 12, 0, 0, 0, 0)
                return y:Encode({ts = dt})
            ");
            r.String.ShouldBe("{\"ts\": \"2024-06-15T12:00:00.000Z\"}\n");
        }

        [Fact]
        public async Task DateTime_Stream_Write_ProducesExact10Bytes()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s  = Stream.New()
                local dt = DateTime.UtcNow()
                Stream.Write(s, dt)
                return tostring(s:len() == 10)
            ");
            r.String.ShouldBe("true");
        }

        // XML text field coverage
        [Fact]
        public async Task Xml_UInt_InTextField_Serializes()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local x = Xml.New()
                local s = x:Encode({tag='root', text=UInt.FromString('999')})
                return tostring(s:find('999') ~= nil)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Xml_Decimal_InTextField_Serializes()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local x = Xml.New()
                local s = x:Encode({tag='root', text=Decimal.FromString('3.14')})
                return tostring(s:find('3.14') ~= nil)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Xml_Identifier_InTextField_Serializes()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local x  = Xml.New()
                local id = Identifier.FromString('00000000-0000-0000-0000-000000000005')
                local s  = x:Encode({tag='root', text=id})
                return tostring(s:find('00000000%-0000%-0000%-0000%-000000000005') ~= nil)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Xml_DateTime_InTextField_Serializes()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local x  = Xml.New()
                local dt = DateTime.New(2025, 3, 1, 0, 0, 0, 0, 0)
                return x:Encode({tag='root', text=dt})
            ");
            r.String.ShouldBe("<?xml version=\"1.0\" encoding=\"UTF-8\"?><root>2025-03-01T00:00:00.000Z</root>");
        }

        // TimeSpan
        [Fact]
        public async Task TimeSpan_Zero_IsUserdata()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return type(TimeSpan.Zero())");
            r.String.ShouldBe("userdata");
        }

        [Fact]
        public async Task TimeSpan_FromSeconds_ToString()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return tostring(TimeSpan.FromSeconds(3661))");

            // 3661 s = 1 h 1 min 1 s  → 01:01:01.000
            r.String.ShouldBe("01:01:01.000");
        }

        [Fact]
        public async Task TimeSpan_FromDays_ToString_IncludesDayComponent()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return tostring(TimeSpan.FromDays(2))");
            r.String.ShouldBe("2.00:00:00.000");
        }

        [Fact]
        public async Task TimeSpan_Negative_ToString_HasLeadingMinus()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return tostring(-TimeSpan.FromSeconds(90))");
            r.String.ShouldBe("-00:01:30.000");
        }

        [Fact]
        public async Task TimeSpan_FromMilliseconds_TotalMilliseconds()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return tostring(math.abs(TimeSpan.FromMilliseconds(1500):TotalMilliseconds() - 1500) < 0.001)");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task TimeSpan_FromMinutes_TotalMinutes()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return tostring(math.abs(TimeSpan.FromMinutes(90):TotalMinutes() - 90) < 0.0001)");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task TimeSpan_FromHours_TotalHours()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return tostring(math.abs(TimeSpan.FromHours(1.5):TotalHours() - 1.5) < 0.0001)");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task TimeSpan_FromDays_TotalDays()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return tostring(math.abs(TimeSpan.FromDays(3):TotalDays() - 3) < 0.0001)");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task TimeSpan_FromTicks_Ticks()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return tostring(TimeSpan.FromTicks(10000000):Ticks() == 10000000)");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task TimeSpan_Components_Days_Hours_Minutes_Seconds_Milliseconds()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                -- 1 day + 2 h + 3 min + 4 s + 5 ms
                local t = TimeSpan.FromDays(1) + TimeSpan.FromHours(2) + TimeSpan.FromMinutes(3)
                        + TimeSpan.FromSeconds(4) + TimeSpan.FromMilliseconds(5)
                return table.concat({tostring(t:Days()), tostring(t:Hours()), tostring(t:Minutes()),
                    tostring(t:Seconds()), tostring(t:Milliseconds())}, '|')
            ");
            r.String.ShouldBe("1|2|3|4|5");
        }

        [Fact]
        public async Task TimeSpan_IsZero_TrueForZero()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return tostring(TimeSpan.Zero():IsZero())");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task TimeSpan_IsZero_FalseForNonZero()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return tostring(TimeSpan.FromSeconds(1):IsZero())");
            r.String.ShouldBe("false");
        }

        [Fact]
        public async Task TimeSpan_IsNegative_TrueForNegative()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return tostring((-TimeSpan.FromSeconds(1)):IsNegative())");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task TimeSpan_IsNegative_FalseForPositive()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return tostring(TimeSpan.FromSeconds(1):IsNegative())");
            r.String.ShouldBe("false");
        }

        [Fact]
        public async Task TimeSpan_Abs_NegativeBecomesPositive()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local neg = -TimeSpan.FromSeconds(5)
                local pos = neg:Abs()
                return 'pos>0=' .. tostring(pos:TotalSeconds() > 0) .. '|neg<0=' .. tostring(neg:TotalSeconds() < 0)
            ");
            r.String.ShouldBe("pos>0=true|neg<0=true");
        }

        // TimeSpan arithmetic
        [Fact]
        public async Task TimeSpan_Add_TwoSpans()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local a = TimeSpan.FromSeconds(30)
                local b = TimeSpan.FromSeconds(30)
                return tostring(math.abs((a + b):TotalSeconds() - 60) < 0.001)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task TimeSpan_Sub_TwoSpans()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local a = TimeSpan.FromSeconds(90)
                local b = TimeSpan.FromSeconds(30)
                return tostring(math.abs((a - b):TotalSeconds() - 60) < 0.001)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task TimeSpan_Mul_ByNumber()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local a = TimeSpan.FromSeconds(10)
                return tostring(math.abs((a * 3):TotalSeconds() - 30) < 0.001)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task TimeSpan_Mul_NumberBySpan()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local a = TimeSpan.FromSeconds(10)
                return tostring(math.abs((3 * a):TotalSeconds() - 30) < 0.001)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task TimeSpan_Div_ByNumber()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local a = TimeSpan.FromSeconds(60)
                return tostring(math.abs((a / 2):TotalSeconds() - 30) < 0.001)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task TimeSpan_Div_ByZero_Errors()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local ok, err = pcall(function()
                    return TimeSpan.FromSeconds(1) / 0
                end)
                return tostring(not ok)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task TimeSpan_Negate_FlipsSign()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local a = TimeSpan.FromSeconds(5)
                return tostring(math.abs((-a):TotalSeconds() + 5) < 0.001)
            ");
            r.String.ShouldBe("true");
        }

        // TimeSpan comparison
        [Fact]
        public async Task TimeSpan_Eq_SameValue()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local a = TimeSpan.FromSeconds(30)
                local b = TimeSpan.FromSeconds(30)
                return tostring(a == b)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task TimeSpan_Eq_DifferentValue()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                return tostring(TimeSpan.FromSeconds(1) == TimeSpan.FromSeconds(2))
            ");
            r.String.ShouldBe("false");
        }

        [Fact]
        public async Task TimeSpan_Lt()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                return tostring(TimeSpan.FromSeconds(1) < TimeSpan.FromSeconds(2))
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task TimeSpan_Le_Equal()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local a = TimeSpan.FromSeconds(5)
                return tostring(a <= a)
            ");
            r.String.ShouldBe("true");
        }

        // DateTime - DateTime → TimeSpan
        [Fact]
        public async Task DateTime_Sub_DateTime_ReturnsTimeSpan()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local a = DateTime.New(2024, 1, 1, 1, 0, 0, 0, 0)
                local b = DateTime.New(2024, 1, 1, 0, 0, 0, 0, 0)
                local ts = a - b
                return type(ts) .. '|hours~1=' .. tostring(math.abs(ts:TotalHours() - 1) < 0.0001)
            ");
            r.String.ShouldBe("userdata|hours~1=true");
        }

        [Fact]
        public async Task DateTime_Sub_DateTime_NegativeSpan()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local earlier = DateTime.New(2024, 1, 1, 0, 0, 0, 0, 0)
                local later   = DateTime.New(2024, 1, 1, 1, 0, 0, 0, 0)
                local ts = earlier - later
                return tostring(ts:IsNegative())
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task DateTime_Add_TimeSpan_ReturnsDateTime()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local dt = DateTime.New(2024, 1, 1, 0, 0, 0, 0, 0)
                local ts = TimeSpan.FromHours(2)
                local result = dt + ts
                return result:Hour() .. '|' .. result:Year()
            ");
            r.String.ShouldBe("2|2024");
        }

        [Fact]
        public async Task DateTime_Sub_TimeSpan_ReturnsDateTime()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local dt = DateTime.New(2024, 1, 2, 3, 0, 0, 0, 0)
                local ts = TimeSpan.FromHours(3)
                local result = dt - ts
                return result:Hour() .. '|' .. result:Day()
            ");
            r.String.ShouldBe("0|2");
        }

        [Fact]
        public async Task DateTime_AddTimeSpan_Method_MatchesOperator()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local dt = DateTime.New(2024, 6, 15, 12, 0, 0, 0, 0)
                local ts = TimeSpan.FromMinutes(90)
                local via_op  = dt + ts
                local via_met = dt:AddTimeSpan(ts)
                return tostring(via_op == via_met)
            ");
            r.String.ShouldBe("true");
        }

        // TimeSpan bridge (C# ↔ Lua)
        [Fact]
        public async Task TimeSpan_Bridge_SmallValue_ReturnedAsLuaType()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return TimeSpan.FromSeconds(42)");
            r.Type.ShouldBe(LuaType.TimeSpan);
            r.AsTimeSpan.ShouldBe(System.TimeSpan.FromSeconds(42));
        }

        [Fact]
        public async Task TimeSpan_Bridge_FromTimeSpan_PushesLuaTimeSpan()
        {
            using KitsuneEngine engine = new();
            engine.SetVariable("ts", LuaValue.FromTimeSpan(System.TimeSpan.FromHours(1.5)));
            LuaValue r = await engine.ExecuteStringAsync("return tostring(math.abs(ts:TotalHours() - 1.5) < 0.0001)");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task TimeSpan_Bridge_NegativeValue_PreservedAcrossBridge()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return -TimeSpan.FromMinutes(30)");
            r.Type.ShouldBe(LuaType.TimeSpan);
            r.AsTimeSpan.TotalMinutes.ShouldBe(-30, tolerance: 0.001);
        }

        [Fact]
        public async Task TimeSpan_Bridge_TickPrecision_Preserved()
        {
            using KitsuneEngine engine = new();

            // 1 tick = 100 ns; well below millisecond resolution
            LuaValue r = await engine.ExecuteStringAsync("return TimeSpan.FromTicks(1)");
            r.Type.ShouldBe(LuaType.TimeSpan);
            r.Int64.ShouldBe(1L);
        }

        [Fact]
        public async Task TimeSpan_Bridge_AsInt64_IsRawTicks()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return TimeSpan.FromSeconds(1)");
            r.AsInt64.ShouldBe(10_000_000L); // 1 s = 10,000,000 ticks
        }

        [Fact]
        public async Task TimeSpan_Bridge_ToString_MatchesLuaFormat()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return TimeSpan.FromSeconds(3661)");
            r.Type.ShouldBe(LuaType.TimeSpan);

            // Lua format always includes milliseconds, unlike .NET TimeSpan.ToString("c") which omits zero fractions.
            r.AsTimeSpan.TotalSeconds.ShouldBe(3661, tolerance: 0.001);
            LuaValue text = await engine.ExecuteStringAsync("return tostring(TimeSpan.FromSeconds(3661))");
            text.String.ShouldBe("01:01:01.000");
        }

        // DateTime bridge (typed binary)
        [Fact]
        public async Task DateTime_Bridge_ReturnedAsLuaTypeDateTime()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return DateTime.New(2024, 3, 15, 10, 30, 45, 0, 0)");
            r.Type.ShouldBe(LuaType.DateTime);
        }

        [Fact]
        public async Task DateTime_Bridge_AsDateTimeOffset_CorrectComponents()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return DateTime.New(2024, 3, 15, 10, 30, 45, 0, 0)");
            var dto = r.AsDateTimeOffset;
            dto.Year.ShouldBe(2024);
            dto.Month.ShouldBe(3);
            dto.Day.ShouldBe(15);
            dto.Hour.ShouldBe(10);
            dto.Minute.ShouldBe(30);
            dto.Second.ShouldBe(45);
        }

        [Fact]
        public async Task DateTime_Bridge_FromDateTime_PushesLuaDateTime()
        {
            using KitsuneEngine engine = new();
            var dto = new DateTimeOffset(2025, 7, 4, 12, 0, 0, TimeSpan.Zero);
            engine.SetVariable("dt", LuaValue.FromDateTime(dto));
            LuaValue r = await engine.ExecuteStringAsync("return dt:Year() .. '|' .. dt:Month() .. '|' .. dt:Day()");
            r.String.ShouldBe("2025|7|4");
        }

        [Fact]
        public async Task DateTime_Bridge_WithUtcOffset_Preserved()
        {
            using KitsuneEngine engine = new();

            // UTC+5:30
            var dto = new DateTimeOffset(2024, 1, 1, 6, 30, 0, TimeSpan.FromMinutes(330));
            engine.SetVariable("dt", LuaValue.FromDateTime(dto));
            LuaValue r = await engine.ExecuteStringAsync("return tostring(dt:OffsetMinutes() == 330)");
            r.String.ShouldBe("true");
        }

        // Decimal bridge (typed binary)
        [Fact]
        public async Task Decimal_Bridge_ReturnedAsLuaTypeDecimal()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return Decimal.FromString('123.456')");
            r.Type.ShouldBe(LuaType.Decimal);
        }

        [Fact]
        public async Task Decimal_Bridge_AsDecimal_CorrectValue()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return Decimal.FromString('99.95')");
            r.AsDecimal.ShouldBe(99.95m);
        }

        [Fact]
        public async Task Decimal_Bridge_FromDecimal_PushesLuaDecimal()
        {
            using KitsuneEngine engine = new();
            engine.SetVariable("d", LuaValue.FromDecimal(3.14m));
            LuaValue r = await engine.ExecuteStringAsync("return tostring(tostring(d):sub(1, 4) == '3.14')");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task Decimal_Bridge_NegativeValue_Preserved()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return Decimal.FromString('-42.5')");
            r.AsDecimal.ShouldBe(-42.5m);
        }

        // Identifier bridge (typed binary)
        [Fact]
        public async Task Identifier_Bridge_ReturnedAsLuaTypeIdentifier()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return Identifier.NewUUID()");
            r.Type.ShouldBe(LuaType.Identifier);
        }

        [Fact]
        public async Task Identifier_Bridge_AsGuid_ValidFormat()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return Identifier.FromString('aabbccdd-eeff-4011-8899-aabbccddeeff')");
            r.Type.ShouldBe(LuaType.Identifier);
            r.AsGuid.ShouldBe(Guid.Parse("aabbccdd-eeff-4011-8899-aabbccddeeff"));
        }

        [Fact]
        public async Task Identifier_Bridge_AsGuid_RoundTrips()
        {
            using KitsuneEngine engine = new();
            var guid = Guid.NewGuid();
            engine.SetVariable("id", LuaValue.FromGuid(guid));
            LuaValue r = await engine.ExecuteStringAsync("return id");
            r.Type.ShouldBe(LuaType.Identifier);
            r.AsGuid.ShouldBe(guid);
        }

        [Fact]
        public async Task Identifier_Bridge_AsIdentifierBytes_Is16Bytes()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return Identifier.NewUUID()");
            r.AsIdentifierBytes.ShouldNotBeNull();
            r.AsIdentifierBytes!.Length.ShouldBe(16);
        }

        // TimeSpan serializer coverage
        [Fact]
        public async Task TimeSpan_Json_EncodesAsString()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local j  = Json.New()
                local ts = TimeSpan.FromSeconds(3661)
                local s  = j:Encode({dur = ts})
                return tostring(s:find('01:01:01.000') ~= nil)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task TimeSpan_Yaml_EncodesAsString()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local y  = Yaml.New()
                local ts = TimeSpan.FromSeconds(90)
                local s  = y:Encode({dur = ts})
                return tostring(s:find('00:01:30.000') ~= nil)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task TimeSpan_Toml_EncodesAsString()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local t  = Toml.New()
                local ts = TimeSpan.FromMinutes(5)
                local s  = t:Encode({dur = ts})
                return tostring(s:find('00:05:00.000') ~= nil)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task TimeSpan_Ini_EncodeScalar()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local i  = Ini.New()
                local ts = TimeSpan.FromHours(1)
                local s  = i:Encode({sec = {dur = ts}})
                return tostring(s:find('01:00:00.000') ~= nil)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task TimeSpan_Xml_InTextField_Serializes()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local x  = Xml.New()
                local ts = TimeSpan.FromSeconds(3661)
                local s  = x:Encode({tag='root', text=ts})
                return tostring(s:find('01:01:01.000') ~= nil)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task TimeSpan_MsgPack_EncodesAsString()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local m  = MsgPack.New()
                local ts = TimeSpan.FromSeconds(3661)
                local v  = m:Decode(m:Encode(ts))
                return tostring(v == '01:01:01.000')
            ");
            r.String.ShouldBe("true");
        }

        // TimeSpan stream read/write
        [Fact]
        public async Task TimeSpan_Stream_Write_Read_RoundTrips()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s  = Stream.New()
                local ts = TimeSpan.FromSeconds(7200)
                Stream.Write(s, ts)
                s:Seek(0)
                local ts2 = Stream.ReadTimeSpan(s)
                return tostring(math.abs(ts2:TotalHours() - 2) < 0.0001)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task TimeSpan_Stream_Write_ProducesExact8Bytes()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s  = Stream.New()
                Stream.Write(s, TimeSpan.FromSeconds(1))
                return tostring(s:len() == 8)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task TimeSpan_Stream_NegativeValue_RoundTrips()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local s  = Stream.New()
                local ts = -TimeSpan.FromMinutes(30)
                Stream.Write(s, ts)
                s:Seek(0)
                local ts2 = Stream.ReadTimeSpan(s)
                return tostring(ts2:IsNegative()) .. '|minutes~-30=' .. tostring(math.abs(ts2:TotalMinutes() + 30) < 0.0001)
            ");
            r.String.ShouldBe("true|minutes~-30=true");
        }

        // INI encoding of DateTime
        [Fact]
        public async Task Ini_Encode_DateTime_WritesKeyAndYear()
        {
            using KitsuneEngine engine = new();

            // DateTime must not fall through to return 0, which would omit the key entirely.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local i  = Ini.New()
                local dt = DateTime.New(2024, 6, 15, 12, 0, 0, 0, 0)
                local s  = i:Encode({sec = {ts = dt}})
                return type(s) .. '|hasKey=' .. tostring(s:find('ts') ~= nil) .. '|hasYear=' .. tostring(s:find('2024') ~= nil)
            ");
            r.String.ShouldBe("string|hasKey=true|hasYear=true");
        }

        // TimeSpan string form (MySQL/Postgres/Redis binders)
        [Fact]
        public async Task TimeSpan_Negative_ToString_IsCanonical()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync("return tostring(-TimeSpan.FromMinutes(90))");
            r.String.ShouldBe("-01:30:00.000");
        }

        // Stream DateTime write/read preserves offset_minutes
        [Fact]
        public async Task DateTime_Stream_Write_Read_PreservesNonZeroOffset()
        {
            using KitsuneEngine engine = new();

            // UTC+5:30 = 330 minutes.
            LuaValue r = await engine.ExecuteStringAsync(@"
                local dt  = DateTime.New(2024, 6, 15, 12, 0, 0, 0, 330)
                local s   = Stream.New()
                Stream.Write(s, dt)
                s:Seek(0)
                local dt2 = Stream.ReadDateTime(s)
                return tostring(dt2:OffsetMinutes() == 330)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task DateTime_Stream_NegativeOffset_RoundTrips()
        {
            using KitsuneEngine engine = new();

            // UTC-5 = -300 minutes
            LuaValue r = await engine.ExecuteStringAsync(@"
                local dt  = DateTime.New(2024, 3, 10, 8, 0, 0, 0, -300)
                local s   = Stream.New()
                Stream.Write(s, dt)
                s:Seek(0)
                local dt2 = Stream.ReadDateTime(s)
                return tostring(dt2:OffsetMinutes() == -300)
            ");
            r.String.ShouldBe("true");
        }

        [Fact]
        public async Task DateTime_Stream_AllComponents_RoundTrip()
        {
            using KitsuneEngine engine = new();
            LuaValue r = await engine.ExecuteStringAsync(@"
                local dt  = DateTime.New(2024, 6, 15, 14, 30, 45, 0, 120)
                local s   = Stream.New()
                Stream.Write(s, dt)
                s:Seek(0)
                local dt2 = Stream.ReadDateTime(s)
                return table.concat({dt2:Year(), dt2:Month(), dt2:Day(), dt2:Hour(), dt2:Minute(), dt2:Second(), dt2:OffsetMinutes()}, '|')
            ");
            r.String.ShouldBe("2024|6|15|14|30|45|120");
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        private static extern uint GetACP();

        // Returns "name|isLink|LinkType|Link|hasReparseTag" for every entry of the link-test folder,
        // from GetAll and GetFileInfo, sorted so the result is stable.
        private static string DescribeLinks(string dir) => @"
            local dir = [[" + dir + @"]]
            local function d(src, e)
                return src .. ':' .. e.FileName .. '|' .. tostring(e.isLink) .. '|' .. tostring(e.LinkType) ..
                    '|' .. tostring(e.Link) .. '|' .. tostring(e.ReparseTag ~= nil)
            end
            local out = {}
            for _, e in ipairs(FileSystem.GetAll(dir)) do
                out[#out + 1] = d('all', e)
                out[#out + 1] = d('info', FileSystem.GetFileInfo(dir .. '\\' .. e.FileName))
            end
            table.sort(out)
            return table.concat(out, '\n')
        ";

        private static string NewLinkTestDir()
        {
            // A long target path must be read in full.
            string dir = Path.Combine(Path.GetTempPath(), "_kitsune_links_" + Guid.NewGuid().ToString("N"), new string('t', 120));
            Directory.CreateDirectory(Path.Combine(dir, "target"));
            return dir;
        }
    }
}
