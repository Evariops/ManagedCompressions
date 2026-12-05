# ManagedCompressions.Zlib

DEFLATE ([RFC 1951](https://www.rfc-editor.org/rfc/rfc1951)), zlib ([RFC 1950](https://www.rfc-editor.org/rfc/rfc1950))
and gzip ([RFC 1952](https://www.rfc-editor.org/rfc/rfc1952)) compression and decompression for .NET, in
fully managed C#.

- It contains no native code: no bundled library and no P/Invoke, so it runs wherever .NET runs on a
  little-endian processor, and it is compatible with trimming and Native AOT.
- Its compressor writes the bytes zlib-ng 2.2.5 writes, the zlib .NET 10 and .NET 11 ship, those of
  .NET 11's `DeflateEncoder`, `ZLibEncoder` and `GZipEncoder.TryCompress`: at every level from 0 to 9,
  every strategy, window and memory level, so its ratios are zlib-ng's.
- Its decompressor accepts and refuses the streams zlib-ng 2.2.5's `inflate` does, and reports why it
  refuses one with zlib-ng's own reason.
- A warm compressor or decompressor allocates nothing.

ManagedCompressions.Zlib is an independent implementation of the formats. It is not affiliated with the
zlib or zlib-ng projects.

## Requirements

ManagedCompressions.Zlib targets .NET 10 (`net10.0`) and .NET 11 (`net11.0`), and has no dependency.

```sh
dotnet add package ManagedCompressions.Zlib
```

From source, reference `src/ManagedCompressions.Zlib/ManagedCompressions.Zlib.csproj`.

## Usage

One set of types serves the three formats, which `ZlibFormat` names: `Deflate` (raw DEFLATE, as
`DeflateStream`), `Zlib` (as `ZLibStream`) and `Gzip` (as `GZipStream`).

### Compression

```csharp
using System.Buffers;
using ManagedCompressions.Zlib;

var compressor = new ZlibCompressor(level: 6, ZlibFormat.Gzip);   // reuse it: it keeps its window and tables

byte[] stream = new byte[ZlibCompressor.GetMaxCompressedLength(content.Length, ZlibFormat.Gzip)];
OperationStatus status = compressor.Compress(content, stream, out int consumed, out int written);
```

`Compress` compresses the whole source into one stream per call: zlib-ng's `deflate(Z_FINISH)` on a new
stream, the stream .NET 11's `TryCompress` writes with the same parameters. It returns `Done`, or
`DestinationTooSmall` when the stream does not fit, which a destination of `GetMaxCompressedLength` bytes
(.NET's bound) rules out. `TryCompress(source, destination, out written)` is the same call, false when the
stream does not fit.

| Parameter | Range | Default |
|:--|:--|:--|
| `level` | 0 (stored) to 9 (densest) | 6, zlib's and .NET's |
| `windowLog` | 8 (256 bytes, which zlib-ng raises to 512) to 15 (32 KiB) | 15 |
| `strategy` | `Default`, `Filtered`, `HuffmanOnly`, `RunLengthEncoding`, `Fixed` | `Default` |
| `ZlibCompressionOptions.MemoryLevel` | 1 to 9: blocks of up to 2^(level+6) symbols | 8, 7 at level 0, as `DeflateEncoder` |

At level 0 the stored blocks are as long as the destination allows, so the bytes depend on its size, as
zlib-ng's do. The gzip header's OS byte is the platform's, as zlib-ng writes it: 10 on Windows, 19 on
Apple's systems, 3 elsewhere.

A compressor is not thread-safe: use one per thread.

### Decompression

```csharp
using System.Buffers;
using ManagedCompressions.Zlib;

var decompressor = new ZlibDecompressor(ZlibFormat.Gzip);   // reuse it: it keeps its tables between streams

byte[] content = new byte[expectedSize];
OperationStatus status = decompressor.Decompress(stream, content, out int consumed, out int written);
```

`Decompress` decodes one whole stream per call, into a destination that must hold all of its content:
none of the formats records its size up front, so store it beside the stream, or grow the destination
and call again.

| status | meaning |
|---|---|
| `Done` | The stream was decoded. `consumed` is its size: what follows it is left alone. |
| `NeedMoreData` | The source ends inside the stream. |
| `DestinationTooSmall` | The content does not fit. |
| `InvalidData` | The source is not a valid stream. |

After a status other than `Done`, nothing has been consumed nor written, so call again with the whole
stream or a larger destination. The bytes of the destination past the content may be overwritten.

The status says what to do next; `decompressor.LastError` says why, naming the check that refused the
stream as zlib-ng's `inflate` names it in its message (`ZlibError.InvalidDistanceTooFarBack` for "invalid
distance too far back", and so on). It is `ZlibError.None` after a call that returns `Done`.

`TryDecompress(source, destination, out written)` is the same call as .NET 11's `TryDecompress`, true when
the source is one whole stream and it decodes.

The names do not clash with `System.IO.Compression`'s: both namespaces can be imported at once.

## What it supports

| | |
|:--|:--|
| Formats | raw DEFLATE, zlib, gzip (one member, as `GZipDecoder`) |
| Compression | levels 0 to 9, the five strategies, windows of 8 to 15 bits, memory levels 1 to 9: zlib-ng 2.2.5's bytes at each |
| Preset dictionaries | no: a zlib stream that needs one is refused (`ZlibError.NeedDictionary`), as .NET refuses it |
| gzip headers | read and checked whole (extra field, name, comment, header CRC); written as zlib-ng writes them, without |
| Validation | accepts and refuses what zlib-ng 2.2.5's `inflate` does, with its reasons, in its order |
| Processors | little-endian, in 64-bit processes: x64 and arm64; 32-bit processes and big-endian processors refused |

## Tests

The tests check the compressor and the decoder against zlib-ng 2.2.5, the library .NET ships in
`System.IO.Compression.Native`. The compressor must write zlib-ng's stream byte for byte at every level,
strategy, window and memory level, in the three formats, on ten kinds of data of 0 bytes to 300 KB, fit
or refuse the destinations zlib-ng fits or refuses, and its streams must decode back. The decoder must
decode every stream zlib-ng writes, and give truncated, damaged and random streams zlib-ng's verdict and
reason. The fuzzing runs the decoder's comparison with each buffer against an inaccessible memory page.
