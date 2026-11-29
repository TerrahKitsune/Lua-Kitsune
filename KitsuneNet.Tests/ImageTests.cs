using KitsuneNet;
using Shouldly;
using Xunit;

namespace KitsuneNet.Tests;

// See KitsuneEngineTests for why both classes share a single collection.
[Collection("KitsuneSequential")]

/// <summary>
/// Tests for the Image module (native PNG decode/encode + pixel editing).
/// Temp file paths are generated from Lua via <c>FileSystem.GetTempFileName()</c>,
/// matching the convention used throughout KitsuneUtilTests.cs.
/// </summary>
public sealed class ImageTests
{
    [Fact]
    public async Task Image_New_DefaultsToFullyTransparent()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local img = Image.New(2, 2)
            local r,g,b,a = img:GetPixel(0, 0)
            return r..','..g..','..b..','..a
        ");
        r.String.ShouldBe("0,0,0,0");
    }

    [Fact]
    public async Task Image_SetPixel_GetPixel_RoundTrips()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local img = Image.New(4, 4)
            img:SetPixel(1, 2, 10, 20, 30, 255)
            local r,g,b,a = img:GetPixel(1, 2)
            return r..','..g..','..b..','..a
        ");
        r.String.ShouldBe("10,20,30,255");
    }

    [Fact]
    public async Task Image_GetPixel_OutOfBounds_Throws()
    {
        using KitsuneEngine engine = new();
        LuaException ex = await Should.ThrowAsync<LuaException>(
            engine.ExecuteStringAsync("local img = Image.New(2,2); return img:GetPixel(5, 5)"));
        ex.Message.ShouldContain("out of bounds");
    }

    [Fact]
    public async Task Image_Save_Open_RoundTrips_Pixels_And_Dimensions()
    {
        string path = Path.Combine(Path.GetTempPath(), $"kitsune_image_roundtrip_{Guid.NewGuid():N}.png");
        try
        {
            using KitsuneEngine engine = new();
            engine.SetVariable("path", path);
            LuaValue r = await engine.ExecuteStringAsync(@"
                local img = Image.New(3, 3)
                img:SetPixel(1, 1, 200, 100, 50, 255)
                img:Save(path)
                local img2 = Image.Open(path)
                local r,g,b,a = img2:GetPixel(1, 1)
                return img2:GetWidth()..'x'..img2:GetHeight()..':'..r..','..g..','..b..','..a
            ");
            r.String.ShouldBe("3x3:200,100,50,255");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Image_Open_MissingOrEmptyFile_Throws()
    {
        using KitsuneEngine engine = new();
        LuaException ex = await Should.ThrowAsync<LuaException>(
            engine.ExecuteStringAsync("return Image.Open(FileSystem.GetTempFileName() .. '_kitsune_missing_xyz.png')"));
        ex.Message.ShouldContain("Image.Open");
    }

    [Fact]
    public async Task Image_SetMetadata_RoundTrips_ThroughSaveAndOpen()
    {
        string path = Path.Combine(Path.GetTempPath(), $"kitsune_image_meta_{Guid.NewGuid():N}.png");
        try
        {
            using KitsuneEngine engine = new();
            engine.SetVariable("path", path);
            LuaValue r = await engine.ExecuteStringAsync(@"
                local img = Image.New(2, 2)
                img:SetMetadata('location', 'sight-glass-1')
                img:Save(path)
                local img2 = Image.Open(path)
                local meta = img2:GetMetadata()
                return meta.width..'x'..meta.height..':'..tostring(meta.tags.location)
            ");
            r.String.ShouldBe("2x2:sight-glass-1");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Image_TextChunk_Latin1_IsDecodedAsUtf8()
    {
        using KitsuneEngine engine = new();

        // tEXt chunks are Latin-1 by spec: "\xA9\xC4" ("©Ä") must come back as UTF-8.
        // The chunk is spliced in just before IEND (the last 12 bytes).
        LuaValue r = await engine.ExecuteStringAsync(@"
            local png = Image.New(1, 1):ToBytes()
            local data = 'Comment\0\xa9\xc4'
            local chunk = string.pack('>I4', #data) .. 'tEXt' .. data
                .. string.pack('>I4', CRC32('tEXt' .. data) & 0xFFFFFFFF)
            local img = Image.FromBytes(png:sub(1, #png - 12) .. chunk .. png:sub(-12))
            local comment = tostring(img:GetMetadata().tags.Comment)
            return (comment:gsub('.', function(c) return string.format('%02x', c:byte()) end))
        ");
        r.String.ShouldBe("c2a9c384");
    }

    [Fact]
    public async Task Image_ToBytes_FromBytes_RoundTrips()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local img = Image.New(2, 2)
            img:SetPixel(0, 0, 1, 2, 3, 4)
            local bytes = img:ToBytes()
            local img2 = Image.FromBytes(bytes)
            local r,g,b,a = img2:GetPixel(0, 0)
            return r..','..g..','..b..','..a
        ");
        r.String.ShouldBe("1,2,3,4");
    }

    [Fact]
    public async Task Image_Crop_ReturnsCorrectDimensionsAndContent()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local img = Image.New(5, 5)
            img:SetPixel(2, 3, 9, 8, 7, 255)
            local cropped = img:Crop(1, 2, 3, 3)
            local r,g,b,a = cropped:GetPixel(1, 1)
            return cropped:GetWidth()..'x'..cropped:GetHeight()..':'..r..','..g..','..b..','..a
        ");
        r.String.ShouldBe("3x3:9,8,7,255");
    }

    [Fact]
    public async Task Image_Resize_Nearest_HasNoBlendedEdges()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local img = Image.New(2, 2)
            img:SetPixel(0, 0, 255, 0, 0, 255)
            img:SetPixel(1, 0, 0, 255, 0, 255)
            img:SetPixel(0, 1, 0, 0, 255, 255)
            img:SetPixel(1, 1, 255, 255, 0, 255)
            local big = img:Resize(4, 4, 'nearest')
            local r1,g1,b1,a1 = big:GetPixel(0, 0)
            local r2,g2,b2,a2 = big:GetPixel(3, 3)
            return (r1..','..g1..','..b1..','..a1)..'|'..(r2..','..g2..','..b2..','..a2)
        ");
        r.String.ShouldBe("255,0,0,255|255,255,0,255");
    }

    [Fact]
    public async Task Image_Resize_UnknownFilter_Throws()
    {
        using KitsuneEngine engine = new();
        LuaException ex = await Should.ThrowAsync<LuaException>(
            engine.ExecuteStringAsync("local img = Image.New(2,2); return img:Resize(4, 4, 'bogus')"));
        ex.Message.ShouldContain("filter");
    }

    [Fact]
    public async Task Image_Resize_ReturnsCorrectDimensions()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local img = Image.New(4, 4)
            local resized = img:Resize(8, 2)
            return resized:GetWidth()..'x'..resized:GetHeight()
        ");
        r.String.ShouldBe("8x2");
    }

    [Fact]
    public async Task Image_Clone_IsIndependentCopy()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local img = Image.New(2, 2)
            img:SetPixel(0, 0, 1, 1, 1, 255)
            local copy = img:Clone()
            copy:SetPixel(0, 0, 9, 9, 9, 255)
            local r1,g1,b1,a1 = img:GetPixel(0, 0)
            local r2,g2,b2,a2 = copy:GetPixel(0, 0)
            return (r1..','..g1..','..b1..','..a1)..'|'..(r2..','..g2..','..b2..','..a2)
        ");
        r.String.ShouldBe("1,1,1,255|9,9,9,255");
    }

    [Fact]
    public async Task Image_Composite_BlendsOntoTarget_LeavesRestUntouched()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local bg = Image.New(4, 4)
            bg:FillRect(0, 0, 4, 4, 255, 255, 255, 255)
            local fg = Image.New(2, 2)
            fg:FillRect(0, 0, 2, 2, 0, 0, 0, 255)
            bg:Composite(fg, 1, 1)
            local r1,g1,b1,a1 = bg:GetPixel(1, 1)
            local r2,g2,b2,a2 = bg:GetPixel(0, 0)
            return (r1..','..g1..','..b1..','..a1)..'|'..(r2..','..g2..','..b2..','..a2)
        ");
        r.String.ShouldBe("0,0,0,255|255,255,255,255");
    }

    [Fact]
    public async Task Image_Diff_ReportsChangedBoundingBox()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local a = Image.New(5, 5)
            local b = a:Clone()
            b:SetPixel(2, 3, 9, 9, 9, 255)
            local x,y,w,h,changed = a:Diff(b)
            return x..','..y..','..w..','..h..','..changed
        ");
        r.String.ShouldBe("2,3,1,1,1");
    }

    [Fact]
    public async Task Image_Diff_NoChanges_ReturnsNilsAndZeroCount()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local a = Image.New(3, 3)
            local b = a:Clone()
            local x,y,w,h,changed = a:Diff(b)
            return tostring(x)..','..tostring(y)..','..tostring(w)..','..tostring(h)..','..tostring(changed)
        ");
        r.String.ShouldBe("nil,nil,nil,nil,0");
    }

    [Fact]
    public async Task Image_DrawCircle_Filled_PaintsCenter()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local img = Image.New(10, 10)
            img:DrawCircle(5, 5, 3, 255, 0, 0, 255, true)
            local r,g,b,a = img:GetPixel(5, 5)
            return r..','..g..','..b..','..a
        ");
        r.String.ShouldBe("255,0,0,255");
    }

    [Fact]
    public async Task Image_DrawLine_PaintsBothEndpoints()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local img = Image.New(10, 10)
            img:DrawLine(1, 1, 8, 1, 0, 255, 0, 255)
            local r1,g1,b1,a1 = img:GetPixel(1, 1)
            local r2,g2,b2,a2 = img:GetPixel(8, 1)
            return (r1..','..g1..','..b1..','..a1)..'|'..(r2..','..g2..','..b2..','..a2)
        ");
        r.String.ShouldBe("0,255,0,255|0,255,0,255");
    }

    [Fact]
    public async Task Image_DrawLine_Antialiased_ProducesPartialCoverageOnAdjacentRow()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local img = Image.New(10, 10)
            img:DrawLine(0, 5, 9, 5, 0, 255, 0, 255, 1, true)
            local r1,g1,b1,a1 = img:GetPixel(5, 5)
            local r2,g2,b2,a2 = img:GetPixel(5, 4)
            local r3,g3,b3,a3 = img:GetPixel(5, 3)
            return (r1..','..g1..','..b1..','..a1)..'|'..(r2..','..g2..','..b2..','..a2)..'|'..(r3..','..g3..','..b3..','..a3)
        ");
        r.String.ShouldBe("0,255,0,128|0,255,0,128|0,0,0,0");
    }

    [Fact]
    public async Task Image_DrawCircle_Antialiased_ProducesPartialCoverageAtBoundary()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local img = Image.New(12, 12)
            img:DrawCircle(5, 5, 3, 0, 0, 255, 255, true, true)
            local r1,g1,b1,a1 = img:GetPixel(5, 5)
            local r2,g2,b2,a2 = img:GetPixel(8, 5)
            return (r1..','..g1..','..b1..','..a1)..'|'..(r2..','..g2..','..b2..','..a2)
        ");
        r.String.ShouldBe("0,0,255,255|0,0,255,128");
    }

    [Fact]
    public async Task Image_RGBtoHSV_HSVtoRGB_RoundTrips_PureRed()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local h, s, v = Image.RGBtoHSV(255, 0, 0)
            local r2, g2, b2 = Image.HSVtoRGB(h, s, v)
            return string.format('%.2f,%.2f,%.2f:%d,%d,%d', h, s, v, r2, g2, b2)
        ");
        r.String.ShouldBe("0.00,1.00,1.00:255,0,0");
    }

    [Fact]
    public async Task Image_RGBtoHSL_HSLtoRGB_RoundTrips_PureRed()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local h, s, l = Image.RGBtoHSL(255, 0, 0)
            local r2, g2, b2 = Image.HSLtoRGB(h, s, l)
            return string.format('%.2f,%.2f,%.2f:%d,%d,%d', h, s, l, r2, g2, b2)
        ");
        r.String.ShouldBe("0.00,1.00,0.50:255,0,0");
    }

    [Fact]
    public async Task Image_Tint_PreservesBrightness_ReplacesHue()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local img = Image.New(2, 2)
            img:FillRect(0, 0, 2, 2, 100, 50, 25, 255)
            img:Tint(255, 0, 0, 1.0)
            local r,g,b,a = img:GetPixel(0, 0)
            return r..','..g..','..b..','..a
        ");
        r.String.ShouldBe("100,0,0,255");
    }

    [Fact]
    public async Task Image_RecolorPalette_SwapsExactMatch_LeavesOthersUntouched()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local img = Image.New(2, 1)
            img:SetPixel(0, 0, 10, 20, 30, 255)
            img:SetPixel(1, 0, 99, 99, 99, 255)
            img:RecolorPalette({ {10, 20, 30, 200, 50, 60, 0} })
            local r1,g1,b1,a1 = img:GetPixel(0, 0)
            local r2,g2,b2,a2 = img:GetPixel(1, 0)
            return (r1..','..g1..','..b1..','..a1)..'|'..(r2..','..g2..','..b2..','..a2)
        ");
        r.String.ShouldBe("200,50,60,255|99,99,99,255");
    }

    [Fact]
    public async Task Image_AdjustHSV_HueShift180_TurnsRedToCyan()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local img = Image.New(1, 1)
            img:SetPixel(0, 0, 255, 0, 0, 255)
            img:AdjustHSV(180)
            local r,g,b,a = img:GetPixel(0, 0)
            return r..','..g..','..b..','..a
        ");
        r.String.ShouldBe("0,255,255,255");
    }

    [Fact]
    public async Task Image_Dither_OnlyProducesPaletteColors()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local img = Image.New(4, 4)
            img:FillRect(0, 0, 4, 4, 128, 128, 128, 255)
            img:Dither({ {0,0,0}, {255,255,255} }, 64)
            local ok = true
            for y = 0, 3 do
                for x = 0, 3 do
                    local r,g,b = img:GetPixel(x, y)
                    if not ((r == 0 or r == 255) and r == g and g == b) then ok = false end
                end
            end
            return tostring(ok)
        ");
        r.String.ShouldBe("true");
    }

    [Fact]
    public async Task Image_Outline_PaintsAdjacentTransparentPixels_LeavesCenterUntouched()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local img = Image.New(5, 5)
            img:SetPixel(2, 2, 9, 9, 9, 255)
            img:Outline(255, 0, 0, 255, 1)
            local r1,g1,b1,a1 = img:GetPixel(1, 2)
            local r2,g2,b2,a2 = img:GetPixel(2, 2)
            return (r1..','..g1..','..b1..','..a1)..'|'..(r2..','..g2..','..b2..','..a2)
        ");
        r.String.ShouldBe("255,0,0,255|9,9,9,255");
    }

    [Fact]
    public async Task Image_Stamp_PastesBrushCenteredOnPoint()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local img = Image.New(10, 10)
            local brush = Image.New(2, 2)
            brush:FillRect(0, 0, 2, 2, 255, 0, 0, 255)
            img:Stamp(brush, 5, 5, 1.0)
            local r,g,b,a = img:GetPixel(5, 5)
            return r..','..g..','..b..','..a
        ");
        r.String.ShouldBe("255,0,0,255");
    }

    [Fact]
    public async Task Image_StrokePath_PaintsAlongWholePath()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local img = Image.New(10, 10)
            local brush = Image.New(1, 1)
            brush:SetPixel(0, 0, 0, 255, 0, 255)
            img:StrokePath(brush, { {1, 1}, {5, 1} }, 1, 1.0)
            local r1,g1,b1,a1 = img:GetPixel(1, 1)
            local r2,g2,b2,a2 = img:GetPixel(3, 1)
            local r3,g3,b3,a3 = img:GetPixel(5, 1)
            return (r1..','..g1..','..b1..','..a1)..'|'..(r2..','..g2..','..b2..','..a2)..'|'..(r3..','..g3..','..b3..','..a3)
        ");
        r.String.ShouldBe("0,255,0,255|0,255,0,255|0,255,0,255");
    }

    [Fact]
    public async Task Image_FlipHorizontal_MirrorsPixels()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local img = Image.New(3, 1)
            img:SetPixel(0, 0, 10, 20, 30, 255)
            local flipped = img:FlipHorizontal()
            local r1,g1,b1,a1 = flipped:GetPixel(2, 0)
            local r2,g2,b2,a2 = flipped:GetPixel(0, 0)
            return (r1..','..g1..','..b1..','..a1)..'|'..(r2..','..g2..','..b2..','..a2)
        ");
        r.String.ShouldBe("10,20,30,255|0,0,0,0");
    }

    [Fact]
    public async Task Image_FlipVertical_MirrorsPixels()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local img = Image.New(1, 3)
            img:SetPixel(0, 0, 10, 20, 30, 255)
            local flipped = img:FlipVertical()
            local r1,g1,b1,a1 = flipped:GetPixel(0, 2)
            return r1..','..g1..','..b1..','..a1
        ");
        r.String.ShouldBe("10,20,30,255");
    }

    [Fact]
    public async Task Image_Rotate90_SwapsDimensions_AndMapsPixelsClockwise()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local img = Image.New(2, 1)
            img:SetPixel(0, 0, 1, 2, 3, 255)
            img:SetPixel(1, 0, 4, 5, 6, 255)
            local rot = img:Rotate90()
            local r1,g1,b1,a1 = rot:GetPixel(0, 0)
            local r2,g2,b2,a2 = rot:GetPixel(0, 1)
            return rot:GetWidth()..'x'..rot:GetHeight()..':'..(r1..','..g1..','..b1..','..a1)..'|'..(r2..','..g2..','..b2..','..a2)
        ");
        r.String.ShouldBe("1x2:1,2,3,255|4,5,6,255");
    }

    [Fact]
    public async Task Image_Blur_IsAlphaAware_PreservesColorRatio()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local img = Image.New(5, 5)
            img:SetPixel(2, 2, 200, 100, 50, 255)
            img:Blur(1, 1)
            local r,g,b,a = img:GetPixel(2, 2)
            return r..','..g..','..b..','..a
        ");
        r.String.ShouldBe("200,100,50,28");
    }

    [Fact]
    public async Task Image_DropShadow_ZeroOffsetNoBlur_PadsCanvasAndTintsSilhouette()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local img = Image.New(2, 2)
            img:FillRect(0, 0, 2, 2, 1, 1, 1, 255)
            local shadow = img:DropShadow(0, 0, 0, 10, 20, 30, 200)
            local r,g,b,a = shadow:GetPixel(2, 2)
            return shadow:GetWidth()..'x'..shadow:GetHeight()..':'..r..','..g..','..b..','..a
        ");
        r.String.ShouldBe("6x6:10,20,30,200");
    }

    [Fact]
    public async Task Image_DropShadow_LargeOffset_DoesNotClip()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local img = Image.New(4, 4)
            img:FillRect(0, 0, 4, 4, 1, 1, 1, 255)
            -- No blur here: with blurRadius=0 the silhouette is an exact copy,
            -- so a clipped placement (the old margin = blurRadius+2 formula,
            -- which ignored offsetX/offsetY) is distinguishable from a correct
            -- one by an exact alpha value, not just 'something nonzero'.
            local shadow = img:DropShadow(44, 22, 0, 0, 0, 0, 255)
            local margin = 0 + 2 + 44
            local r,g,b,a = shadow:GetPixel(margin + 44, margin + 22)
            return shadow:GetWidth()..'x'..shadow:GetHeight()..':'..a
        ");
        r.String.ShouldBe("96x96:255");
    }

    [Fact]
    public async Task Image_Invert_FlipsRGB_LeavesAlpha()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local img = Image.New(1, 1)
            img:SetPixel(0, 0, 10, 20, 30, 255)
            img:Invert()
            local r,g,b,a = img:GetPixel(0, 0)
            return r..','..g..','..b..','..a
        ");
        r.String.ShouldBe("245,235,225,255");
    }

    [Fact]
    public async Task Image_Grayscale_ReducesToLuminance()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local img = Image.New(1, 1)
            img:SetPixel(0, 0, 255, 0, 0, 255)
            img:Grayscale()
            local r,g,b,a = img:GetPixel(0, 0)
            return r..','..g..','..b..','..a
        ");
        r.String.ShouldBe("76,76,76,255");
    }

    [Fact]
    public async Task Image_AdjustBrightnessContrast_AppliesAdditiveBrightness()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local img = Image.New(1, 1)
            img:SetPixel(0, 0, 100, 100, 100, 255)
            img:AdjustBrightnessContrast(50, 0)
            local r,g,b,a = img:GetPixel(0, 0)
            return r..','..g..','..b..','..a
        ");
        r.String.ShouldBe("150,150,150,255");
    }

    [Fact]
    public async Task Image_Threshold_SplitsIntoTwoTones()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local img = Image.New(2, 1)
            img:SetPixel(0, 0, 200, 200, 200, 255)
            img:SetPixel(1, 0, 10, 10, 10, 255)
            img:Threshold(150, 255, 0, 0, 255)
            local r1,g1,b1,a1 = img:GetPixel(0, 0)
            local r2,g2,b2,a2 = img:GetPixel(1, 0)
            return (r1..','..g1..','..b1..','..a1)..'|'..(r2..','..g2..','..b2..','..a2)
        ");
        r.String.ShouldBe("255,0,0,255|0,0,0,0");
    }

    [Fact]
    public async Task Image_ApplyMask_ScalesAlphaByMaskAlpha()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local img = Image.New(2, 1)
            img:FillRect(0, 0, 2, 1, 100, 150, 200, 255)
            local mask = Image.New(2, 1)
            mask:SetPixel(0, 0, 0, 0, 0, 255)
            mask:SetPixel(1, 0, 0, 0, 0, 0)
            img:ApplyMask(mask)
            local a1 = select(4, img:GetPixel(0, 0))
            local a2 = select(4, img:GetPixel(1, 0))
            return a1..','..a2
        ");
        r.String.ShouldBe("255,0");
    }

    [Fact]
    public async Task Image_Noise_IsDeterministicForSameSeed()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local img1 = Image.New(3, 3)
            img1:FillRect(0, 0, 3, 3, 128, 128, 128, 255)
            img1:Noise(30, 42)
            local img2 = Image.New(3, 3)
            img2:FillRect(0, 0, 3, 3, 128, 128, 128, 255)
            img2:Noise(30, 42)
            local same = true
            for y = 0, 2 do
                for x = 0, 2 do
                    local r1,g1,b1 = img1:GetPixel(x, y)
                    local r2,g2,b2 = img2:GetPixel(x, y)
                    same = same and r1 == r2 and g1 == g2 and b1 == b2
                end
            end
            local r1 = img1:GetPixel(1, 1)
            return tostring(same)..'|'..r1
        ");
        r.String.ShouldBe("true|121");
    }

    [Fact]
    public async Task Image_FillGradientLinear_InterpolatesAlongAxis()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local img = Image.New(2, 1)
            img:FillGradientLinear(0, 0, 0, 0, 0, 255, 2, 0, 200, 0, 0, 255)
            local r1 = select(1, img:GetPixel(0, 0))
            local r2 = select(1, img:GetPixel(1, 0))
            return r1..','..r2
        ");
        r.String.ShouldBe("50,150");
    }

    [Fact]
    public async Task Image_FillGradientRadial_MatchesInnerColorAtCenter()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local img = Image.New(3, 3)
            img:FillGradientRadial(1.5, 1.5, 2, 255, 0, 0, 255, 0, 0, 255, 255)
            local r,g,b,a = img:GetPixel(1, 1)
            return r..','..g..','..b..','..a
        ");
        r.String.ShouldBe("255,0,0,255");
    }

    [Fact]
    public async Task Image_FillPolygon_FillsInsideLeavesOutsideUntouched()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local img = Image.New(10, 10)
            img:FillPolygon({ {1, 1}, {8, 1}, {1, 8} }, 0, 255, 0, 255)
            local r1,g1,b1,a1 = img:GetPixel(2, 2)
            local r2,g2,b2,a2 = img:GetPixel(8, 8)
            return (r1..','..g1..','..b1..','..a1)..'|'..(r2..','..g2..','..b2..','..a2)
        ");
        r.String.ShouldBe("0,255,0,255|0,0,0,0");
    }

    [Fact]
    public async Task Image_DrawText_RendersDigitGlyph()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local img = Image.New(4, 5)
            img:DrawText('1', 0, 0, 255, 255, 255, 255)
            local a00 = select(4, img:GetPixel(0, 0))
            local a10 = select(4, img:GetPixel(1, 0))
            local a04 = select(4, img:GetPixel(0, 4))
            local a24 = select(4, img:GetPixel(2, 4))
            return a00..','..a10..','..a04..','..a24
        ");
        r.String.ShouldBe("0,255,255,255");
    }

    [Fact]
    public async Task Image_ExtractPalette_RanksMostFrequentColorFirst()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local img = Image.New(2, 3)
            img:SetPixel(0, 0, 255, 0, 0, 255)
            img:SetPixel(1, 0, 255, 0, 0, 255)
            img:SetPixel(0, 1, 255, 0, 0, 255)
            img:SetPixel(1, 1, 255, 0, 0, 255)
            img:SetPixel(0, 2, 0, 0, 255, 255)
            local palette = img:ExtractPalette(2)
            return palette[1].r..','..palette[1].g..','..palette[1].b..','..palette[1].count
        ");
        r.String.ShouldBe("255,0,0,4");
    }

    [Fact]
    public async Task Image_PadCanvas_GrowsCanvasAndPlacesOriginalAtOffset()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local img = Image.New(2, 3)
            img:SetPixel(0, 0, 255, 0, 0, 255)
            img:SetPixel(1, 2, 0, 0, 255, 128)
            local p = img:PadCanvas(1, 2, 3, 4)
            local function px(x, y) return table.concat({ p:GetPixel(x, y) }, ',') end
            return p:GetWidth() .. 'x' .. p:GetHeight()
                .. '|' .. px(1, 2)
                .. '|' .. px(2, 4)
                .. '|' .. px(0, 0)
                .. '|' .. px(5, 8)
        ");
        r.String.ShouldBe("6x9|255,0,0,255|0,0,255,128|0,0,0,0|0,0,0,0");
    }

    [Fact]
    public async Task Image_PadCanvas_LeavesSourceUnchanged()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local img = Image.New(2, 3)
            img:SetPixel(0, 0, 255, 0, 0, 255)
            img:PadCanvas(5, 5, 5, 5)
            return img:GetWidth() .. 'x' .. img:GetHeight() .. '|' .. table.concat({ img:GetPixel(0, 0) }, ',')
        ");
        r.String.ShouldBe("2x3|255,0,0,255");
    }

    [Fact]
    public async Task Image_PadCanvas_ZeroPadding_ReturnsSameSizedCopy()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local img = Image.New(2, 3)
            img:SetPixel(1, 1, 9, 8, 7, 255)
            local p = img:PadCanvas(0, 0, 0, 0)
            return p:GetWidth() .. 'x' .. p:GetHeight() .. '|' .. table.concat({ p:GetPixel(1, 1) }, ',')
        ");
        r.String.ShouldBe("2x3|9,8,7,255");
    }

    [Fact]
    public async Task Image_PadCanvas_NegativePadding_Throws()
    {
        using KitsuneEngine engine = new();
        LuaException ex = await Should.ThrowAsync<LuaException>(
            engine.ExecuteStringAsync("return Image.New(2, 2):PadCanvas(-1, 0, 0, 0)"));
        ex.Message.ShouldContain("padding must be non-negative");
    }

    [Fact]
    public async Task Image_PadCanvas_MissingArgument_Throws()
    {
        using KitsuneEngine engine = new();
        LuaException ex = await Should.ThrowAsync<LuaException>(
            engine.ExecuteStringAsync("return Image.New(2, 2):PadCanvas(1, 2, 3)"));
        ex.Message.ShouldContain("PadCanvas");
    }

    // MakeGif(w, h, colors) builds a GIF with one solid-colour frame per entry in colors
    // (palette index: 0 red, 1 blue, 2 green, 3 black). Every pixel is written as its own
    // LZW literal after a clear code, so the 3-bit code width never has to grow.
    private const string GifBuilder = @"
        local function MakeGif(w, h, colors)
            local out = { 'GIF89a', string.pack('<I2I2BBB', w, h, 0x91, 0, 0), '\255\0\0\0\0\255\0\255\0\0\0\0' }
            for _, color in ipairs(colors) do
                local bytes, acc, bits = {}, 0, 0
                local function put(code)
                    acc = acc | (code << bits)
                    bits = bits + 3
                    while bits >= 8 do
                        bytes[#bytes + 1] = string.char(acc & 0xFF)
                        acc = acc >> 8
                        bits = bits - 8
                    end
                end
                for _ = 1, w * h do put(4); put(color) end
                put(5)
                if bits > 0 then bytes[#bytes + 1] = string.char(acc & 0xFF) end
                local data = table.concat(bytes)
                out[#out + 1] = '\33\249\4\4' .. string.pack('<I2', 10) .. '\0\0'
                out[#out + 1] = '\44' .. string.pack('<I2I2I2I2B', 0, 0, w, h, 0)
                out[#out + 1] = '\2' .. string.char(#data) .. data .. '\0'
            end
            out[#out + 1] = '\59'
            return table.concat(out)
        end
    ";

    [Fact]
    public async Task Image_AnimatedGif_ReportsFrames_And_PicksFrame()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(GifBuilder + @"
            local gif = MakeGif(2, 2, { 0, 1 })
            local first = Image.FromBytes(gif)
            local second = Image.FromBytes(gif, 2)
            return first:GetMetadata().frames .. '|' .. table.concat({ first:GetPixel(1, 1) }, ',')
                .. '|' .. second:GetMetadata().frames .. '|' .. table.concat({ second:GetPixel(1, 1) }, ',')
        ");
        r.String.ShouldBe("2|255,0,0,255|2|0,0,255,255");
    }

    [Fact]
    public async Task Image_Open_AnimatedGif_PicksFrame()
    {
        string path = Path.Combine(Path.GetTempPath(), $"kitsune_image_frames_{Guid.NewGuid():N}.gif");
        try
        {
            using KitsuneEngine engine = new();
            engine.SetVariable("path", path);
            LuaValue r = await engine.ExecuteStringAsync(GifBuilder + @"
                local f = io.open(path, 'wb')
                f:write(MakeGif(3, 2, { 0, 2, 1 }))
                f:close()
                local img = Image.Open(path, 3)
                return img:GetWidth() .. 'x' .. img:GetHeight() .. '|' .. img:GetMetadata().frames
                    .. '|' .. table.concat({ img:GetPixel(2, 1) }, ',')
            ");
            r.String.ShouldBe("3x2|3|0,0,255,255");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Image_AnimatedGif_FramePastEnd_Throws()
    {
        using KitsuneEngine engine = new();
        LuaException ex = await Should.ThrowAsync<LuaException>(
            engine.ExecuteStringAsync(GifBuilder + "return Image.FromBytes(MakeGif(2, 2, { 0, 1 }), 3)"));
        ex.Message.ShouldContain("frame 3 is past the end (the image has 2 frames)");
    }

    [Fact]
    public async Task Image_StillImages_HaveOneFrame_And_IgnoreFrame()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(GifBuilder + @"
            local gif = Image.FromBytes(MakeGif(2, 2, { 2 }), 3)
            local png = Image.New(1, 1)
            png:SetPixel(0, 0, 1, 2, 3, 255)
            local decoded = Image.FromBytes(png:ToBytes(), 3)
            return gif:GetMetadata().frames .. '|' .. table.concat({ gif:GetPixel(0, 0) }, ',')
                .. '|' .. png:GetMetadata().frames .. '|' .. decoded:GetMetadata().frames
                .. '|' .. table.concat({ decoded:GetPixel(0, 0) }, ',')
        ");
        r.String.ShouldBe("1|0,255,0,255|1|1|1,2,3,255");
    }

    [Fact]
    public async Task Image_FrameCount_SurvivesCopies()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(GifBuilder + @"
            local img = Image.FromBytes(MakeGif(4, 4, { 0, 1, 2 }), 2)
            local copies = { img:Crop(0, 0, 2, 2), img:Resize(8, 8), img:Clone(), img:FlipHorizontal(), img:Rotate90() }
            local counts = {}
            for i, copy in ipairs(copies) do counts[i] = copy:GetMetadata().frames end
            return table.concat(counts, ',')
        ");
        r.String.ShouldBe("3,3,3,3,3");
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("1.5")]
    [InlineData("'two'")]
    public async Task Image_InvalidFrame_Throws(string frame)
    {
        using KitsuneEngine engine = new();
        LuaException ex = await Should.ThrowAsync<LuaException>(
            engine.ExecuteStringAsync($"return Image.FromBytes(Image.New(1, 1):ToBytes(), {frame})"));
        ex.Message.ShouldContain("bad argument #2");
    }

    [Fact]
    public async Task Image_Svg_FromBytes_RendersAtDeclaredSize()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local img = Image.FromBytes('<svg xmlns=""http://www.w3.org/2000/svg"" width=""4"" height=""2""><rect width=""4"" height=""2"" fill=""#ff0000""/></svg>')
            return img:GetWidth() .. 'x' .. img:GetHeight() .. '|' .. img:GetMetadata().frames
                .. '|' .. table.concat({ img:GetPixel(1, 1) }, ',')
        ");
        r.String.ShouldBe("4x2|1|255,0,0,255");
    }

    [Fact]
    public async Task Image_Svg_ViewBoxSize_And_Prolog()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local svg = '\xEF\xBB\xBF<?xml version=""1.0""?>\n<!-- icon -->\n'
                .. '<!DOCTYPE svg PUBLIC ""-//W3C//DTD SVG 1.1//EN"" ""http://www.w3.org/Graphics/SVG/1.1/DTD/svg11.dtd"" [ <!ENTITY a ""b""> ]>\n'
                .. '<svg viewBox=""0 0 10 5""><rect width=""10"" height=""5"" fill=""blue""/></svg>'
            local img = Image.FromBytes(svg)
            return img:GetWidth() .. 'x' .. img:GetHeight() .. '|' .. table.concat({ img:GetPixel(5, 2) }, ',')
        ");
        r.String.ShouldBe("10x5|0,0,255,255");
    }

    [Fact]
    public async Task Image_Svg_Open_FromFile()
    {
        string path = Path.Combine(Path.GetTempPath(), $"kitsune_image_svg_{Guid.NewGuid():N}.svg");
        try
        {
            File.WriteAllText(path, "<svg width=\"3\" height=\"3\"><circle cx=\"1.5\" cy=\"1.5\" r=\"1.5\" fill=\"#00ff00\"/></svg>");
            using KitsuneEngine engine = new();
            engine.SetVariable("path", path);
            LuaValue r = await engine.ExecuteStringAsync(@"
                local img = Image.Open(path)
                return img:GetWidth() .. 'x' .. img:GetHeight() .. '|' .. table.concat({ img:GetPixel(1, 1) }, ',')
            ");
            r.String.ShouldBe("3x3|0,255,0,255");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Image_FromSvg_ChosenSize_KeepsAspect_And_Centres()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local svg = '<svg viewBox=""0 0 10 5""><rect width=""10"" height=""5"" fill=""blue""/></svg>'
            local byWidth = Image.FromSvg(svg, 100)
            local byHeight = Image.FromSvg(svg, nil, 20)
            local both = Image.FromSvg(svg, 100, 100)
            local declared = Image.FromSvg(svg)
            local _, _, _, top = both:GetPixel(50, 10)
            local _, _, middle = both:GetPixel(50, 50)
            return byWidth:GetWidth() .. 'x' .. byWidth:GetHeight() .. '|' .. byHeight:GetWidth() .. 'x' .. byHeight:GetHeight()
                .. '|' .. both:GetWidth() .. 'x' .. both:GetHeight() .. '|' .. top .. ',' .. middle
                .. '|' .. declared:GetWidth() .. 'x' .. declared:GetHeight()
        ");
        r.String.ShouldBe("100x50|40x20|100x100|0,255|10x5");
    }

    [Fact]
    public async Task Image_FromSvg_CurrentColor_RendersBlack()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local icon = '<svg width=""24"" height=""24"" viewBox=""0 0 24 24"" fill=""none"" stroke=""currentColor"" stroke-width=""4""><path d=""M2 12h20""/></svg>'
            return table.concat({ Image.FromSvg(icon, 48):GetPixel(24, 24) }, ',')
        ");
        r.String.ShouldBe("0,0,0,255");
    }

    [Theory]
    [InlineData("Image.FromSvg('not an svg')", "not an SVG")]
    [InlineData("Image.FromSvg(Image.New(1, 1):ToBytes())", "not an SVG")]
    [InlineData("Image.FromSvg('<svg width=\"1\" height=\"1\"></svg>', 0)", "width must be 1 to 16384")]
    [InlineData("Image.FromSvg('<svg width=\"1\" height=\"1\"></svg>', nil, 20000)", "height must be 1 to 16384")]
    [InlineData("Image.FromBytes('<svg width=\"20000\" height=\"10\"></svg>')", "over the 16384 px limit")]
    [InlineData("Image.FromSvg('<svg viewBox=\"0 0 1 10\"></svg>', 16384)", "over the 16384 px limit")]
    [InlineData("Image.FromBytes('<svg></svg>')", "has no size")]
    public async Task Image_Svg_Errors(string call, string message)
    {
        using KitsuneEngine engine = new();
        LuaException ex = await Should.ThrowAsync<LuaException>(engine.ExecuteStringAsync("return " + call));
        ex.Message.ShouldContain(message);
    }

    // Encoded with libwebp 1.6.0 (WebPEncodeLosslessRGBA, WebPEncodeRGB at quality 90, WebPAnimEncoder):
    // lossless: 4x2 blue, (0,0) red, (1,0) green at alpha 128; lossy: 16x16 (200,100,50);
    // animated: 4x4, three lossless frames red, green, blue.
    private const string WebpSamples = @"
        local losslessWebp = Base64.Decode('UklGRiwAAABXRUJQVlA4TCAAAAAvA0AAEBcw/wKCIv9HExAU+T+agKDouuWCdyZMQkT/Iw==')
        local lossyWebp = Base64.Decode('UklGRj4AAABXRUJQVlA4IDIAAADQAQCdASoQABAAAMASJaACdLoB+AADsAD+2ib/7vN+09e09f1M//jKnyA/4yp/xcwAAA==')
        local animatedWebp = Base64.Decode('UklGRrQAAABXRUJQVlA4WAoAAAACAAAAAwAAAwAAQU5JTQYAAAD/////AABBTk1GKAAAAAAAAAAAAAMAAAMAAGQAAAJWUDhMDwAAAC8DwAAABxD9j/4HIqL/AQBBTk1GKAAAAAAAAAAAAAMAAAMAAGQAAABWUDhMDwAAAC8DwAAAB9D/iP4HIqL/AQBBTk1GKAAAAAAAAAAAAAMAAAMAAGQAAABWUDhMDwAAAC8DwAAABxDR//4HIqL/AQA=')
        local function px(img, x, y) return table.concat({ img:GetPixel(x, y) }, ',') end
    ";

    [Fact]
    public async Task Image_Webp_Lossless_KeepsExactPixelsAndAlpha()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(WebpSamples + @"
            local img = Image.FromBytes(losslessWebp, 5)
            return img:GetWidth() .. 'x' .. img:GetHeight() .. '|' .. img:GetMetadata().frames
                .. '|' .. px(img, 0, 0) .. '|' .. px(img, 1, 0) .. '|' .. px(img, 3, 1)
        ");
        r.String.ShouldBe("4x2|1|255,0,0,255|0,255,0,128|0,0,255,255");
    }

    [Fact]
    public async Task Image_Webp_Lossy_DecodesCloseToSource()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(WebpSamples + @"
            local img = Image.FromBytes(lossyWebp)
            local red, green, blue, alpha = img:GetPixel(8, 8)
            local close = math.abs(red - 200) <= 8 and math.abs(green - 100) <= 8 and math.abs(blue - 50) <= 8
            return img:GetWidth() .. 'x' .. img:GetHeight() .. '|' .. tostring(close) .. '|' .. alpha
        ");
        r.String.ShouldBe("16x16|true|255");
    }

    [Fact]
    public async Task Image_Webp_Animated_PicksEachFrame()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(WebpSamples + @"
            local first = Image.FromBytes(animatedWebp)
            return first:GetMetadata().frames .. '|' .. px(first, 2, 2)
                .. '|' .. px(Image.FromBytes(animatedWebp, 2), 2, 2)
                .. '|' .. px(Image.FromBytes(animatedWebp, 3), 2, 2)
        ");
        r.String.ShouldBe("3|255,0,0,255|0,255,0,255|0,0,255,255");
    }

    [Fact]
    public async Task Image_Webp_Open_FromFile_PicksFrame()
    {
        string path = Path.Combine(Path.GetTempPath(), $"kitsune_image_webp_{Guid.NewGuid():N}.webp");
        try
        {
            using KitsuneEngine engine = new();
            engine.SetVariable("path", path);
            LuaValue r = await engine.ExecuteStringAsync(WebpSamples + @"
                local f = io.open(path, 'wb')
                f:write(animatedWebp)
                f:close()
                local img = Image.Open(path, 2)
                return img:GetWidth() .. 'x' .. img:GetHeight() .. '|' .. px(img, 0, 3)
            ");
            r.String.ShouldBe("4x4|0,255,0,255");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("Image.FromBytes(animatedWebp, 4)", "frame 4 is past the end (the image has 3 frames)")]
    [InlineData("Image.FromBytes('RIFF\\0\\0\\0\\0WEBPVP8 garbage')", "not a valid WebP")]
    public async Task Image_Webp_Errors(string call, string message)
    {
        using KitsuneEngine engine = new();
        LuaException ex = await Should.ThrowAsync<LuaException>(engine.ExecuteStringAsync(WebpSamples + "return " + call));
        ex.Message.ShouldContain(message);
    }

    // From libavif's tests/data at tag v1.4.1 (github.com/AOMediaCodec/libavif): white_1x1.avif,
    // colors-animated-8bpc.avif (150x150, 5 frames: black, blue, green, red, yellow),
    // colors-animated-12bpc-keyframes-0-2-3.avif (64x64, 5 frames, 12-bit with alpha) and
    // alpha_noispe.avif (80x80 with alpha, missing the spec-required ispe box). AVIF is lossy,
    // so colours are compared with a tolerance.
    private const string AvifSamples = @"
        local whiteAvif = Base64.Decode('AAAAIGZ0eXBhdmlmAAAAAGF2aWZtaWYxbWlhZk1BMUEAAADybWV0YQAAAAAAAAAoaGRscgAAAAAAAAAAcGljdAAAAAAAAAAAAAAAAGxpYmF2aWYAAAAADnBpdG0AAAAAAAEAAAAeaWxvYwAAAABEAAABAAEAAAABAAABGgAAABcAAAAoaWluZgAAAAAAAQAAABppbmZlAgAAAAABAABhdjAxQ29sb3IAAAAAamlwcnAAAABLaXBjbwAAABRpc3BlAAAAAAAAAAEAAAABAAAAEHBpeGkAAAAAAwgICAAAAAxhdjFDgSAAAAAAABNjb2xybmNseAABAA0ABoAAAAAXaXBtYQAAAAAAAAABAAEEAQKDBAAAAB9tZGF0EgAKBzgABhAQ0GkyCh/wP///xAAAr3A=')
        local animated8Avif = Base64.Decode('AAAALGZ0eXBhdmlzAAAAAGF2aWZhdmlzbXNmMWlzbzhtaWYxbWlhZk1BMUIAAADybWV0YQAAAAAAAAAoaGRscgAAAAAAAAAAcGljdAAAAAAAAAAAAAAAAGxpYmF2aWYAAAAADnBpdG0AAAAAAAEAAAAeaWxvYwAAAABEAAABAAEAAAABAAAD/wAAACcAAAAoaWluZgAAAAAAAQAAABppbmZlAgAAAAABAABhdjAxQ29sb3IAAAAAamlwcnAAAABLaXBjbwAAABRpc3BlAAAAAAAAAJYAAACWAAAAEHBpeGkAAAAAAwgICAAAAAxhdjFDgQAMAAAAABNjb2xybmNseAABAA0ABoAAAAAXaXBtYQAAAAAAAAABAAEEAQKDBAAAAtltb292AAAAeG12aGQBAAAAAAAAAOEeaPkAAAAA4R5o+QAAAB4AAAAAAAAABQABAAABAAAAAAAAAAAAAAAAAQAAAAAAAAAAAAAAAAAAAAEAAAAAAAAAAAAAAAAAAEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAABAAACWXRyYWsAAABodGtoZAEAAAEAAAAA4R5o+QAAAADhHmj5AAAAAQAAAAAAAAAAAAAABQAAAAAAAAAAAAAAAAAAAAAAAQAAAAAAAAAAAAAAAAAAAAEAAAAAAAAAAAAAAAAAAEAAAAAAlgAAAJYAAAAAACxlZHRzAAAAJGVsc3QBAAAAAAAAAQAAAAAAAAAFAAAAAAAAAAAAAQAAAAABvW1kaWEAAAAsbWRoZAEAAAAAAAAA4R5o+QAAAADhHmj5AAAAHgAAAAAAAAAFVcQAAAAAAChoZGxyAAAAAAAAAABwaWN0AAAAAAAAAAAAAAAAbGliYXZpZgAAAAFhbWluZgAAABR2bWhkAAAAAQAAAAAAAAAAAAAAJGRpbmYAAAAcZHJlZgAAAAAAAAABAAAADHVybCAAAAABAAABIXN0YmwAAACVc3RzZAAAAAAAAAABAAAAhWF2MDEAAAAAAAAAAQAAAAAAAAAAAAAAAAAAAAAAlgCWAEgAAABIAAAAAAAAAAEKQU9NIENvZGluZwAAAAAAAAAAAAAAAAAAAAAAAAAAAAAY//8AAAAMYXYxQ4EADAAAAAATY29scm5jbHgAAQANAAaAAAAAEGNjc3QAAAAAfAAAAAAAABhzdHRzAAAAAAAAAAEAAAAFAAAAAQAAABxzdHNjAAAAAAAAAAEAAAABAAAABQAAAAEAAAAoc3RzegAAAAAAAAAAAAAABQAAACcAAABxAAAABQAAAB4AAAAZAAAAFHN0Y28AAAAAAAAAAQAAA/8AAAAUc3RzcwAAAAAAAAABAAAAAQAAANxtZGF0EgAKDgAAAAO8rKm18iAhoNCAMhMQAIOAAACAAAAA68WmLgwN0VFAEgAyIygE4EAAACNDMAAAQAAEAAAI5GaQkUd/bswFI5vBHMZ0y37gMiMoAuCAAACjRMAAAEgABAAAJmbJSe35/O0RIFSFz19JmBBbIDIjMAPCAACBRoyAAACQAAgAHzrN8rMpo3C2RLHZWpMfPFZgFMQSABoBqBIAMhowBkQJgAFGjIAAAJAACAAzocBgRoYgfc/0/BIAMhUwCAARMAFGjIAAAJAACACzLt4uzyA=')
        local animated12Avif = Base64.Decode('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')
        local alphaAvif = Base64.Decode('AAAAGGZ0eXBhdmlmAAAAAG1pZjFtaWFmAAABZ21ldGEAAAAAAAAAIWhkbHIAAAAAAAAAAHBpY3QAAAAAAAAAAAAAAAAAAAAADnBpdG0AAAAAAAEAAAAsaWxvYwAAAABEAAACAAEAAAABAAACxwAAArQAAgAAAAEAAAGHAAABQAAAADhpaW5mAAAAAAACAAAAFWluZmUCAAAAAAEAAGF2MDEAAAAAFWluZmUCAAAAAAIAAGF2MDEAAAAAGmlyZWYAAAAAAAAADmF1eGwAAgABAAEAAACuaXBycAAAAIppcGNvAAAAFGlzcGUAAAAAAAAAUAAAAFAAAAAMYXYxQ4E/AAAAAAAQcGl4aQAAAAADCAgIAAAADGF2MUOBHxwAAAAADnBpeGkAAAAAAQgAAAA4YXV4QwAAAAB1cm46bXBlZzptcGVnQjpjaWNwOnN5c3RlbXM6YXV4aWxpYXJ5OmFscGhhAAAAABxpcG1hAAAAAAAAAAIAAQMBggMAAgOEBgUAAAP8bWRhdBIACgYf2afPLVAyswJkO4t/UB+wD+QEEAIOAQoAAAAZAACL9RZCuaCWadggTodsG7HHL3BnD4cUvNWNIeQh2EYHUt0/xZW4LnBGbTIfT/va+N1e9cSZvEzuVSX2T2Mt5o3UZjBnJXIegLp5goyPPJpkysBHfDpyBoqQQzC7CTPTFl7CS2ObnicohRdIUzidebNh8+v7sIVngYXtpYS0CeYEDHR6mEH3a6eNcCXcLcHa+gMR+0kL1NTH9E+RctKxT1V6ktyQZQwjb9OTjUhxrCQ5hcABJ378J6hBjOtr3RMXYzO/vE73+iHDtmP5jdS3VaiDaatV9p64RXHrOJcLqFD1rGH2WnVEzZrQrpqOoVbZcmOiVOOjUMBdMImk99gyb3dKF45aYAQCjBx8SooKTUgXTDDrWFdk8ILyJvbECW4wEgAKCT/Zp88tAQ0G0DKkBWRtjtDJRf6/mA/8BBgAAAAAAACJ6SAIIIqw6+gdLy9wPWzk7/jJmG4fkV35EGELWqiAAfgYgu+HJMNICbO4UNBzhXmS+lEOABxpDdYa/fmQqwohYQoapaxUtwfQBuUmIpRMMEFmt7g+LtSlxZp9E/CXT1DSJCujdTrEZxcxb/reqkGWAk0iQxxcr7LMwu8WFwyTNlFFhEDMa0iZbNilegT/c00Ph9pyyItI4OA8aE2+VCrlOtARWzawNSn6LtF7gQrJCIZZsYN2E9p6PZLSKwvP51J/oE6R/ft/JyEITgDHWRDwgDQaJbFzdP77PnBD4nz73dnmOByLSOW718tato5omSIj2PMB8X/jZ7EEwvxDHECBMrne/1jFzYBhOTNItszZBqpiSWchDKvT5IH1MfjsOz2iQRfUyLq4fGrOMQyYwduUbeb2Fc3IkX/qr5n3THLiEcobMW3oCnzOYjwVSN36fTv8IDKugbJ9S7zk/cffC8lHFMCsk8nGDgIc0nkh8FG5bRSgmYv2Da1x0iNcWk6H865Ni6p9bfVThSl+rJQsCnh71R/irOLLvpVPZWfLPGhlKXpvsS4QMLokc4EHXMOXLpe6u65u5gpsQcf68ZRn/oLQuJTWk49cKjqW9TzrNXRv/qy6XtzFP6faw7MjKcQNG7sdXxFu7uJHtQGcRjsNQ5wF8p9eCGMKFYz1IPpiY0Ys4fDy4ORFTS4IP60lrQbfKl+Xk/IiBOIRYlcMMidqaHOc6SM+nW32NLNcYDBOzo597iO4nQ3G7Rx+Bm1xAFADydweGAfU/e7EVDZ5bws46EHScudWWzNPSsu9gm/0rinZf9/0sFNdpIrNzEcVh4a+AawXREahDeyeWzyxoDTyy4AHhzVgyIig+jwLa9FuN0EUUd4=')
        local function near(img, x, y, r, g, b, a)
            local pr, pg, pb, pa = img:GetPixel(x, y)
            return math.abs(pr - r) <= 8 and math.abs(pg - g) <= 8 and math.abs(pb - b) <= 8 and math.abs(pa - a) <= 8
        end
    ";

    [Fact]
    public async Task Image_Avif_Still_Decodes()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(AvifSamples + @"
            local img = Image.FromBytes(whiteAvif, 4)
            return img:GetWidth() .. 'x' .. img:GetHeight() .. '|' .. img:GetMetadata().frames .. '|' .. tostring(near(img, 0, 0, 255, 255, 255, 255))
        ");
        r.String.ShouldBe("1x1|1|true");
    }

    [Fact]
    public async Task Image_Avif_Animated_PicksEachFrame()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(AvifSamples + @"
            local expected = { { 0, 0, 0 }, { 0, 0, 255 }, { 0, 128, 0 }, { 255, 0, 0 }, { 255, 255, 0 } }
            local results = { Image.FromBytes(animated8Avif):GetMetadata().frames }
            for i, c in ipairs(expected) do
                local img = Image.FromBytes(animated8Avif, i)
                results[#results + 1] = img:GetWidth() .. 'x' .. img:GetHeight() .. ':' .. tostring(near(img, 75, 75, c[1], c[2], c[3], 255))
            end
            return table.concat(results, '|')
        ");
        r.String.ShouldBe("5|150x150:true|150x150:true|150x150:true|150x150:true|150x150:true");
    }

    [Fact]
    public async Task Image_Avif_12Bit_ConvertsTo8Bit_WithAlpha()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(AvifSamples + @"
            local first = Image.FromBytes(animated12Avif)
            local third = Image.FromBytes(animated12Avif, 3)
            return first:GetWidth() .. 'x' .. first:GetHeight() .. '|' .. first:GetMetadata().frames
                .. '|' .. tostring(near(first, 32, 32, 255, 120, 255, 255)) .. '|' .. tostring(near(third, 32, 32, 0, 136, 0, 125))
        ");
        r.String.ShouldBe("64x64|5|true|true");
    }

    [Fact]
    public async Task Image_Avif_Alpha_And_LenientParsing()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(AvifSamples + @"
            local img = Image.FromBytes(alphaAvif)
            local _, _, _, corner = img:GetPixel(0, 0)
            local _, _, _, centre = img:GetPixel(40, 40)
            return img:GetWidth() .. 'x' .. img:GetHeight() .. '|' .. corner .. '|' .. centre
        ");
        r.String.ShouldBe("80x80|0|255");
    }

    [Fact]
    public async Task Image_Avif_Open_FromFile_PicksFrame()
    {
        string path = Path.Combine(Path.GetTempPath(), $"kitsune_image_avif_{Guid.NewGuid():N}.avif");
        try
        {
            using KitsuneEngine engine = new();
            engine.SetVariable("path", path);
            LuaValue r = await engine.ExecuteStringAsync(AvifSamples + @"
                local f = io.open(path, 'wb')
                f:write(animated8Avif)
                f:close()
                return tostring(near(Image.Open(path, 4), 10, 10, 255, 0, 0, 255))
            ");
            r.String.ShouldBe("true");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("Image.FromBytes(animated8Avif, 6)", "frame 6 is past the end (the image has 5 frames)")]
    [InlineData("Image.FromBytes('\\0\\0\\0\\24ftypavif\\0\\0\\0\\0avifmif1garbage')", "failed to decode (parsing")]
    public async Task Image_Avif_Errors(string call, string message)
    {
        using KitsuneEngine engine = new();
        LuaException ex = await Should.ThrowAsync<LuaException>(engine.ExecuteStringAsync(AvifSamples + "return " + call));
        ex.Message.ShouldContain(message);
    }
}
