# DDS Mip Budget

A read-only C# CLI for estimating the **tightly packed texture payload** of DDS assets before they ship. It shows the byte cost of each stored mip, including all array layers and cube faces, and can fail a build when a bundle of textures exceeds an exact byte limit.

## Use

Build with the .NET 8 SDK:

```sh
dotnet build -c Release
dotnet bin/Release/net8.0/dds-mip-budget.dll --max-bytes 67108864 sky.dds terrain.dds
dotnet bin/Release/net8.0/dds-mip-budget.dll --json --max-bytes 67108864 sky.dds terrain.dds
```

For the Windows x64 ZIP, extract all files and run `dds-mip-budget.exe` with the same arguments. It requires the **.NET 8 x64 Runtime**. Only files explicitly listed on the command line are inspected. Use `--` before filenames beginning with a hyphen.

- **0:** All inputs valid; the total is within the budget, or no budget was supplied.
- **1:** All inputs valid; the total strictly exceeds the budget.
- **2:** Invalid arguments, unreadable files, unsupported DDS layout, malformed input, or arithmetic overflow. No partial JSON is emitted.

The JSON report includes `schemaVersion`, `totalBytes`, `maxBytes`, `overBudget`, and per-texture and per-mip totals. All byte quantities are integers.

## Scope and assumptions

- DDS Texture2D, DX10 2D arrays, DX10 cube arrays, and complete legacy cubemaps are supported. Volumes, DX10 1D textures, and partial legacy cubes are rejected.
- Supports legacy DXT1–DXT5, ATI1/ATI2, BC4U/BC4S/BC5U/BC5S; DXGI BC1–BC7 variants; and explicit 32-bit RGBA/BGRA/RGBX/BGRX layouts. Other formats are rejected rather than guessed.
- BC mips use one full block for each partial 4×4 region, including sub-4×4 mips. RGBA mips are tightly packed at four bytes per texel. Dimensions halve toward 1×1, and only the encoded mip count is costed (zero means one level).
- The tool checks the file is long enough for the estimated payload. It does not decode or authenticate pixels, enforce graphics-device size limits, or interpret pitch hints and trailing bytes. The estimate excludes DDS headers, disk padding, GPU allocation alignment and driver overhead, streaming, and duplicated runtime copies. It is **not** a direct VRAM measurement.

## Test

The optional test suite uses Python 3 only to generate synthetic DDS fixtures and run the compiled C# CLI; there are no additional Python or NuGet package dependencies.

```sh
dotnet build -c Release
python3 test_cli.py dotnet bin/Release/net8.0/dds-mip-budget.dll
```

Format references: [Microsoft DDS guide](https://learn.microsoft.com/en-us/windows/win32/direct3ddds/dx-graphics-dds-pguide), [DX10 header](https://learn.microsoft.com/en-us/windows/win32/direct3ddds/dds-header-dxt10), [DXGI formats](https://learn.microsoft.com/en-us/windows/win32/api/dxgiformat/ne-dxgiformat-dxgi_format).
