using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;

return Run(args);

static int Run(string[] args)
{
    if (args.Length == 1 && args[0] is "-h" or "--help")
    {
        Console.WriteLine("dds-mip-budget [--json] [--max-bytes N] [--] FILE.dds [FILE.dds ...]");
        return 0;
    }
    try
    {
        var files = new List<string>();
        ulong? budget = null;
        bool json = false, end = false;
        for (int i = 0; i < args.Length; i++)
        {
            if (!end && args[i] == "--") { end = true; continue; }
            if (!end && args[i] == "--json")
            {
                if (json) throw new ArgumentException("Duplicate --json.");
                json = true;
            }
            else if (!end && args[i] == "--max-bytes")
            {
                if (budget.HasValue || ++i >= args.Length ||
                    !ulong.TryParse(args[i], NumberStyles.None, CultureInfo.InvariantCulture, out ulong value))
                    throw new ArgumentException("--max-bytes requires one nonnegative integer.");
                budget = value;
            }
            else if (!end && args[i].StartsWith('-'))
                throw new ArgumentException($"Unknown option: {args[i]}");
            else files.Add(args[i]);
        }
        if (files.Count == 0) throw new ArgumentException("Supply at least one DDS file. See --help.");
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var textures = new List<Texture>();
        ulong total = 0;
        foreach (string file in files)
        {
            if (!seen.Add(Path.GetFullPath(file)))
                throw new ArgumentException($"Same path specified more than once: {file}");
            try
            {
                var texture = ReadTexture(file);
                textures.Add(texture);
                total = checked(total + texture.PayloadBytes);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or OverflowException)
            {
                throw new InvalidDataException($"{file}: {e.Message}", e);
            }
        }

        bool exceeds = budget.HasValue && total > budget.Value;
        if (json)
            Console.WriteLine(JsonSerializer.Serialize(new Report(1, total, budget, exceeds, textures),
                new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        else
        {
            foreach (var t in textures)
            {
                Console.WriteLine($"{t.File}: {t.Format} {t.Width}x{t.Height}; {t.Layers} layer(s), {t.Faces} face(s), {t.PayloadBytes} B");
                foreach (var m in t.Mips)
                    Console.WriteLine($"  mip {m.Level}: {m.Width}x{m.Height}  {m.BytesPerFace} B/face  {m.TotalBytes} B total");
            }
            Console.WriteLine($"Total: {total} B" + (budget.HasValue ? $"; limit: {budget.Value} B ({(exceeds ? "over" : "within")})" : ""));
        }
        return exceeds ? 1 : 0;
    }
    catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException or InvalidDataException or OverflowException)
    {
        Console.Error.WriteLine(e.Message);
        return 2;
    }
}

static Texture ReadTexture(string file)
{
    using var stream = File.OpenRead(file);
    Span<byte> header = stackalloc byte[128];
    Read(stream, header, "DDS header");
    if (!header[..4].SequenceEqual("DDS "u8)) throw new InvalidDataException("Expected DDS magic.");
    if (U32(header, 4) != 124 || U32(header, 76) != 32)
        throw new InvalidDataException("Invalid DDS header size.");
    uint width = U32(header, 16), height = U32(header, 12);
    uint mipCount = Math.Max(1U, U32(header, 28));
    if (width == 0 || height == 0) throw new InvalidDataException("Texture dimensions must be positive.");
    int maxMips = System.Numerics.BitOperations.Log2(Math.Max(width, height)) + 1;
    if (mipCount > maxMips) throw new InvalidDataException($"Mip count exceeds maximum of {maxMips} for those dimensions.");
    uint caps2 = U32(header, 112);
    if ((caps2 & 0x200000U) != 0 || (U32(header, 8) & 0x800000U) != 0 || U32(header, 24) > 1)
        throw new InvalidDataException("Volume textures are unsupported.");
    uint pf = U32(header, 80);
    string fourcc = Encoding.ASCII.GetString(header[84..88]);
    uint layers = 1, faces = 1;
    Format format;
    if ((pf & 4) != 0 && fourcc == "DX10")
    {
        Span<byte> dx10 = stackalloc byte[20];
        Read(stream, dx10, "DX10 header");
        if (U32(dx10, 4) != 3) throw new InvalidDataException("Only DX10 Texture2D resources are supported.");
        layers = U32(dx10, 12);
        if (layers == 0) throw new InvalidDataException("DX10 array size must be positive.");
        faces = (U32(dx10, 8) & 4) == 0 ? 1U : 6U;
        format = Dxgi(U32(dx10, 0));
    }
    else
    {
        if ((caps2 & 0xFE00U) != 0)
        {
            if ((caps2 & 0xFE00U) != 0xFE00U)
                throw new InvalidDataException("Partial or inconsistent legacy cubemap faces are unsupported.");
            faces = 6;
        }
        format = (pf & 4) != 0 ? fourcc switch
        {
            "DXT1" => new("BC1", 4, 8),
            "DXT2" or "DXT3" => new("BC2", 4, 16),
            "DXT4" or "DXT5" => new("BC3", 4, 16),
            "ATI1" or "BC4U" or "BC4S" => new("BC4", 4, 8),
            "ATI2" or "BC5U" or "BC5S" => new("BC5", 4, 16),
            _ => throw new InvalidDataException($"Unsupported legacy FourCC 0x{U32(header, 84):X8}.")
        } : LegacyRgb(header, pf);
    }

    if (faces == 6 && width != height) throw new InvalidDataException("Cubemaps must be square.");
    checked
    {
        var mips = new List<Mip>();
        ulong total = 0;
        for (int i = 0; i < mipCount; i++)
        {
            uint w = Math.Max(1U, width >> i), h = Math.Max(1U, height >> i);
            ulong dw = ((ulong)w + format.Block - 1) / format.Block;
            ulong dh = ((ulong)h + format.Block - 1) / format.Block;
            ulong perFace = dw * dh * format.UnitBytes;
            ulong levelTotal = perFace * layers * faces;
            mips.Add(new(i, w, h, perFace, levelTotal));
            total += levelTotal;
        }
        if (total > (ulong)(stream.Length - stream.Position))
            throw new InvalidDataException($"Truncated payload: needs at least {total} B after the header.");
        return new(file, format.Name, width, height, layers, faces, total, mips);
    }
}

static Format LegacyRgb(ReadOnlySpan<byte> h, uint flags)
{
    uint r = U32(h, 92), g = U32(h, 96), b = U32(h, 100), a = U32(h, 104);
    if ((flags & 0x40U) == 0 || U32(h, 88) != 32 ||
        (a != 0 && a != 0xFF000000U) || g != 0x0000FF00U)
        throw new InvalidDataException("Unsupported legacy RGB layout.");
    return (r, b) switch
    {
        (0x000000FF, 0x00FF0000) => new(a == 0 ? "RGBX8" : "RGBA8", 1, 4),
        (0x00FF0000, 0x000000FF) => new(a == 0 ? "BGRX8" : "BGRA8", 1, 4),
        _ => throw new InvalidDataException("Unsupported legacy RGB channel masks.")
    };
}

static Format Dxgi(uint code) => code switch
{
    >= 70 and <= 72 => new("BC1", 4, 8),
    >= 73 and <= 75 => new("BC2", 4, 16),
    >= 76 and <= 78 => new("BC3", 4, 16),
    >= 79 and <= 81 => new("BC4", 4, 8),
    >= 82 and <= 84 => new("BC5", 4, 16),
    >= 94 and <= 96 => new("BC6H", 4, 16),
    >= 97 and <= 99 => new("BC7", 4, 16),
    >= 27 and <= 32 => new("RGBA8", 1, 4),
    87 or 90 or 91 => new("BGRA8", 1, 4),
    88 or 92 or 93 => new("BGRX8", 1, 4),
    _ => throw new InvalidDataException($"Unsupported DXGI format {code}.")
};

static uint U32(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);
static void Read(Stream stream, Span<byte> buffer, string description)
{
    try { stream.ReadExactly(buffer); }
    catch (EndOfStreamException e) { throw new InvalidDataException($"Truncated {description}.", e); }
}

sealed record Format(string Name, uint Block, uint UnitBytes);
sealed record Mip(int Level, uint Width, uint Height, ulong BytesPerFace, ulong TotalBytes);
sealed record Texture(string File, string Format, uint Width, uint Height, uint Layers, uint Faces,
    ulong PayloadBytes, List<Mip> Mips);
sealed record Report(int SchemaVersion, ulong TotalBytes, ulong? MaxBytes, bool OverBudget, List<Texture> Textures);
