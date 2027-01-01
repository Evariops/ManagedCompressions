# ManagedCompressions

[![CI](https://github.com/Evariops/ManagedCompressions/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/Evariops/ManagedCompressions/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](https://github.com/Evariops/ManagedCompressions/blob/main/LICENSE)
[![.NET 10 | 11](https://img.shields.io/badge/.NET-10%20%7C%2011-512BD4.svg)](https://dotnet.microsoft.com/download)

Zstandard, LZ4, Brotli, XZ and zlib for .NET, written entirely in C#. No native library and no P/Invoke:
the packages trim, compile with Native AOT, and run wherever .NET runs on x64 or arm64.

- **Upstream's bytes.** The compressors write exactly what libzstd 1.6.0, lz4 1.12.0, brotli 1.1.1 and
  liblzma 5.8.5 write, at every level. The decoders accept and refuse the same inputs, with a few
  documented exceptions. Differential tests against the native libraries check both.
- **Fast.** Zstandard decompresses 1.2–1.5× as fast as native libzstd on arm64 and at 0.9× on x64. Brotli
  and zlib decompress large inputs faster than the libraries .NET ships, LZ4 at lz4's speed or a little
  faster on arm64 and within 5 % of it on x64, and XZ 1.15× as fast as liblzma on arm64, at two thirds of its
  speed on x64 ([performance](#performance)).
- **No allocation once warm.** A reused compressor or decompressor allocates nothing per call: its
  buffers grow to the largest input it has seen, then stay.
- **Built for untrusted input.** Bounded memory, continuous fuzzing, and every buffer tested against
  guard pages ([guarantees](https://github.com/Evariops/ManagedCompressions/blob/main/docs/security.md)).

## Packages

| Package | Formats | NuGet |
|:--|:--|:--|
| [ManagedCompressions.Zstd](https://github.com/Evariops/ManagedCompressions/blob/main/src/ManagedCompressions.Zstd/README.md) | Zstandard (RFC 8878), dictionaries, multithreaded frames | [![NuGet](https://img.shields.io/nuget/v/ManagedCompressions.Zstd.svg)](https://www.nuget.org/packages/ManagedCompressions.Zstd) |
| [ManagedCompressions.Lz4](https://github.com/Evariops/ManagedCompressions/blob/main/src/ManagedCompressions.Lz4/README.md) | LZ4 blocks and frames (`.lz4`) | [![NuGet](https://img.shields.io/nuget/v/ManagedCompressions.Lz4.svg)](https://www.nuget.org/packages/ManagedCompressions.Lz4) |
| [ManagedCompressions.Brotli](https://github.com/Evariops/ManagedCompressions/blob/main/src/ManagedCompressions.Brotli/README.md) | Brotli (RFC 7932) | [![NuGet](https://img.shields.io/nuget/v/ManagedCompressions.Brotli.svg)](https://www.nuget.org/packages/ManagedCompressions.Brotli) |
| [ManagedCompressions.Xz](https://github.com/Evariops/ManagedCompressions/blob/main/src/ManagedCompressions.Xz/README.md) | `.xz` and `.lzma` files, raw LZMA and LZMA2 | [![NuGet](https://img.shields.io/nuget/v/ManagedCompressions.Xz.svg)](https://www.nuget.org/packages/ManagedCompressions.Xz) |
| [ManagedCompressions.Zlib](https://github.com/Evariops/ManagedCompressions/blob/main/src/ManagedCompressions.Zlib/README.md) | DEFLATE, zlib and gzip (RFC 1950–1952) | [![NuGet](https://img.shields.io/nuget/v/ManagedCompressions.Zlib.svg)](https://www.nuget.org/packages/ManagedCompressions.Zlib) |

The zlib package is written from the RFCs rather than ported. Its compressed streams are its own, and
its decoder gives the same verdicts as zlib-ng, the zlib inside .NET.

## Getting started

```sh
dotnet add package ManagedCompressions.Zstd
```

Each package has a `Stream` that works like .NET's `GZipStream`:

```csharp
using System.IO.Compression;
using ManagedCompressions.Zstd;

using (var zstd = new ZstdStream(File.Create("data.zst"), CompressionLevel.Optimal))
{
    input.CopyTo(zstd);
}

using (var zstd = new ZstdStream(File.OpenRead("data.zst"), CompressionMode.Decompress))
{
    zstd.CopyTo(output);
}
```

On buffers, keep a compressor and a decompressor and reuse them: warm, they allocate nothing.

```csharp
using ManagedCompressions.Zstd;

var compressor = new ZstdCompressor(level: 3);
byte[] compressed = new byte[ZstdCompressor.GetMaxCompressedLength(data.Length)];
compressor.Compress(data, compressed, out _, out int compressedLength);

var decompressor = new ZstdDecompressor();
byte[] decompressed = new byte[data.Length];
decompressor.Decompress(compressed.AsSpan(0, compressedLength), decompressed, out _, out _);
```

The other packages follow the same pattern:

| Package | Stream | Into a span, in one call | Piece by piece (`OperationStatus`) |
|:--|:--|:--|:--|
| Zstd | `ZstdStream` | `ZstdCompressor`, `ZstdDecompressor` | `ZstdEncoder`, `ZstdDecoder` |
| Lz4 | `Lz4Stream` | `Lz4FrameCompressor`; blocks: `Lz4Compressor`, `Lz4Block` | `Lz4FrameEncoder`, `Lz4FrameDecoder` |
| Brotli | `BrotliCompressionStream` | `BrotliCompressor`, `BrotliDecompressor` | `BrotliStreamEncoder`, `BrotliStreamDecoder` |
| Xz | `XzStream`, `LzmaStream` | `XzCompressor`, `XzDecompressor` | `XzEncoder`, `XzDecoder` |
| Zlib | `ZlibCompressionStream` | `ZlibCompressor`, `ZlibDecompressor` | `ZlibStreamEncoder`, `ZlibStreamDecoder` |

Each package's README covers the rest: options, dictionaries, checksums, parallel compression, error
codes.

## Performance

Managed speed divided by native speed on silesia.tar (211 MB), one thread, .NET 11, across the levels
measured. Above 1.00× the managed code is faster. The arm64 figures are those of the code after 0.6.0, faster
there than 0.6.0. **The x64 ones, but for zlib's level 1, predate 0.6.0**, which is faster in most cases, and
have yet to be measured again.

| Codec | Against | Decompression, arm64 | x64 | Compression, arm64 | x64 |
|:--|:--|--:|--:|--:|--:|
| Zstandard | libzstd 1.6.0 | 1.17–1.34× | 0.89–0.91× | 0.97–1.07× | 0.98–1.05× |
| LZ4 | lz4 1.11.1, NativeCompressions' build | 1.14–1.16× | 0.95–0.98× | 1.06–1.27× | 0.92–0.99× |
| LZ4 | lz4 1.12.0, built from source | 1.06–1.07× | | 1.00–1.24× | |
| Brotli | the brotli .NET ships | 1.14–1.37× | 1.01–1.24× | 1.00–1.29× | 0.93–1.23× |
| XZ | liblzma 5.8.5, built from source | 1.14–1.18× | 0.66–0.67× | 1.13–1.41× | 1.01–1.42× |
| zlib | zlib-ng, the zlib .NET ships | 1.49–1.55× | 1.09–1.19× | 1.04–1.74× | 0.87–1.41× |

On small records, where each call's fixed cost dominates, the ratios spread. On arm64, Zstandard compresses
up to 1.6× as fast, zlib 2.3×, XZ 8.6×, and Brotli from 1.2× to 1.9× by quality, but LZ4's levels 3 to 9 run
at 0.95×; on x64, up to 1.3×, 1.8×, 22×, and from 0.8× to 38×. Measured on an Apple M4 Pro under macOS and an
AMD Ryzen 9 7950X under Linux.
Under Windows some ratios differ, because the native libraries are built otherwise. Every level, workload and caveat is in
[docs/performance.md](https://github.com/Evariops/ManagedCompressions/blob/main/docs/performance.md).

## Requirements

.NET 10 or .NET 11, in a 64-bit process on a little-endian processor: x64 or arm64. Elsewhere (x86,
32-bit Arm, WebAssembly, IBM Z) the constructors throw `PlatformNotSupportedException`. The packages have
no dependency, but for the Xz package's on System.IO.Hashing, for CRC32.

## Documentation

- Each package's README, linked [above](#packages): usage, options, and where it differs from its
  reference.
- [Formats and features](https://github.com/Evariops/ManagedCompressions/blob/main/docs/formats.md): what each package supports, and what it does not.
- [Conventions](https://github.com/Evariops/ManagedCompressions/blob/main/docs/conventions.md): where the packages behave differently from
  `System.IO.Compression`.
- [Performance](https://github.com/Evariops/ManagedCompressions/blob/main/docs/performance.md): every benchmark, the method, and how to reproduce it.
- [Security guarantees](https://github.com/Evariops/ManagedCompressions/blob/main/docs/security.md): what the decoders promise on untrusted input.
- [Testing](https://github.com/Evariops/ManagedCompressions/blob/main/docs/testing.md): how correctness and memory safety are checked.
- [Contributing](https://github.com/Evariops/ManagedCompressions/blob/main/CONTRIBUTING.md) and [reporting a vulnerability](https://github.com/Evariops/ManagedCompressions/blob/main/SECURITY.md).

## License

[MIT](https://github.com/Evariops/ManagedCompressions/blob/main/LICENSE). The compressors are derived from libzstd (BSD-3-Clause) and lz4 (BSD-2-Clause), and
Brotli's tables from brotli (MIT); those parts remain under their own licenses, as
[NOTICE](https://github.com/Evariops/ManagedCompressions/blob/main/NOTICE) sets out. Every package carries both files.

This project is not affiliated with the zstd, lz4, brotli, xz or zlib-ng projects, nor with Cysharp,
Google or Meta.
