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
- Its streams write and read what .NET 11's `DeflateStream`, `ZLibStream` and `GZipStream` write and
  read, and its stream encoder and decoder answer each call as .NET 11's encoders and decoders do.
- A warm compressor, decompressor, stream encoder or stream decoder allocates nothing.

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

### Streams

`ZlibCompressionStream` is a managed `DeflateStream`, `ZLibStream` and `GZipStream` in one, the format
`ZlibFormat` names: it compresses what is written to it, or decompresses what it reads, synchronously or
asynchronously, with no size limit.

```csharp
using System.IO.Compression;
using ManagedCompressions.Zlib;

using (var output = new ZlibCompressionStream(file, CompressionLevel.Optimal, ZlibFormat.Gzip))   // or ZlibCompressionOptions
{
    input.CopyTo(output);   // the bytes GZipStream writes for the same writes and flushes
}

using var reader = new ZlibCompressionStream(compressedFile, CompressionMode.Decompress, ZlibFormat.Gzip);
reader.CopyTo(destination);   // InvalidDataException for an invalid stream
```

It does what .NET 11's streams do, call by call:

- Writing, the same bytes for the same writes, flushes and level, `CompressionLevel` mapped as .NET maps
  it: `NoCompression` 0, `Fastest` 1, `Optimal` 6, `SmallestSize` 9. Disposing of the stream ends it,
  even when nothing was written to it, as .NET 11's streams do (.NET 10's write nothing then).
- Reading, the same counts and bytes for the same reads, and `CopyTo` the same writes to its
  destination: it hands the underlying stream's bytes to the decoder as that stream's own `CopyTo` gives
  them, as .NET's does. A gzip stream may hold several members, read as one content.
- A stream cut short ends where the underlying stream ends, without an exception, unless .NET's
  `System.IO.Compression.UseStrictValidation` switch is set. Invalid data throws `InvalidDataException`,
  and a zlib stream that needs a preset dictionary an `IOException`, as .NET's `ZLibException` is one.
  Once the stream has ended, a seekable underlying stream is moved back to just after it, as .NET 11's
  streams move it.
- One operation at a time, synchronous or asynchronous: another one meanwhile, on any thread, throws
  `InvalidOperationException`.

Underneath, `ZlibStreamEncoder` and `ZlibStreamDecoder` work piece by piece, as .NET 11's
`DeflateEncoder`, `ZLibEncoder` and `GZipEncoder` and their decoders do:

```csharp
var encoder = new ZlibStreamEncoder(level: 6, ZlibFormat.Gzip);
OperationStatus status = encoder.Compress(piece, destination, out int consumed, out int written, isFinalBlock: false);
status = encoder.Flush(destination, out written);   // everything so far, decodable, ending on a byte boundary

var decoder = new ZlibStreamDecoder(ZlibFormat.Gzip);
status = decoder.Decompress(nextBytes, destination, out consumed, out written);   // NeedMoreData: give it more
```

`ZlibStreamEncoder` is zlib-ng's `deflate`, called as .NET 11 calls it: the same status, the same bytes
consumed and written, call by call. `ZlibStreamDecoder` is zlib-ng's `inflate(Z_NO_FLUSH)`: the same
status, counts and bytes, the same reason when it refuses a stream, the input it takes to the bit, and
the last 32 KiB of content kept for the matches of the calls after. It decodes one gzip member, as
`GZipDecoder` does.

After `Reset`, an encoder writes what a new one writes. .NET 11's `Reset` calls zlib-ng 2.2.5's
`deflateReset`, which keeps the stream before in its window, whose bytes past the end of the input its
match search reads, and at level 1 a block of the stream before left open: after a reset, .NET's
encoders may write other bytes than a new one, and so other sizes, which tell something of the stream
before. Here, nothing of one stream reaches the next.

An empty span made with `default` is taken as an empty array is. .NET hands zlib-ng a null pointer for
it, which zlib-ng refuses: there, .NET's `Flush` throws, and its decoders refuse an empty source into an
empty destination.

The names do not clash with `System.IO.Compression`'s: both namespaces can be imported at once.

## What it supports

| | |
|:--|:--|
| Formats | raw DEFLATE, zlib, gzip: one member per stream for the decoders, as `GZipDecoder`; several in `ZlibCompressionStream`, as `GZipStream` |
| Compression | levels 0 to 9, the five strategies, windows of 8 to 15 bits, memory levels 1 to 9: zlib-ng 2.2.5's bytes at each |
| Preset dictionaries | no: a zlib stream that needs one is refused (`ZlibError.NeedDictionary`), as .NET refuses it |
| gzip headers | read and checked whole (extra field, name, comment, header CRC); written as zlib-ng writes them, without |
| Streaming | `ZlibCompressionStream`, both ways: .NET 11's streams' bytes, reads and copies; `ZlibStreamEncoder`, zlib-ng's streamed bytes, flushes included; `ZlibStreamDecoder`, any size, a window of 32 KiB |
| Validation | accepts and refuses what zlib-ng 2.2.5's `inflate` does, with its reasons, in its order |
| Processors | little-endian, in 64-bit processes: x64 and arm64; 32-bit processes and big-endian processors refused |

## How it is fast

### Compression

The compressor is zlib-ng's `deflate`, ported line for line so that it writes zlib-ng's bytes: the same
strategies, match finders, trees and bit writer. Where zlib-ng has vector code, so does it: the match
finder compares 32 bytes at a time, the hash tables slide on vectors, Adler-32 sums on vectors, and the
gzip CRC-32 folds with carry-less multiplications, 512 bits at a time with AVX-512.

- **State kept between calls.** .NET's `TryCompress` initializes a zlib-ng stream at every call,
  allocating its window, hash tables and buffers (some 340 KiB with the default window and memory
  level), and frees them at the end; a `ZlibCompressor` or a `ZlibStreamEncoder` keeps them, and clears
  what a new stream needs cleared.

### Decompression

The decoder is not zlib-ng's `inflate`: it gives the same verdicts on the same streams, and decodes
the way libdeflate does.

- **Straight into the destination.** A call of `ZlibDecompressor` decodes one whole stream into the
  caller's buffer, which holds every byte a match can refer to: no window to copy through, no state to
  save between calls.
- **A fast loop and a careful one.** While 32 bytes of input and 293 of output remain, a loop decodes
  without checks but the stream's own. It refills its 64-bit bit buffer with one 8-byte load and no
  branch, decodes up to three literals per refill, and copies a match 16 or 32 bytes at a time, past
  its end into the margin. Near either end, a careful loop pulls one byte at a time, as zlib-ng does,
  so that it finds the end of the input or of the destination where zlib-ng finds it.
- **The next code looked up before the match is copied.** The entry of the code after a match is
  fetched, and the buffer refilled, before the match's bytes are copied, so that the copy overlaps the
  lookup; a length's or a distance's extra bits come out of the bits saved before its code was consumed.
- **Root tables of 11 bits**, where zlib-ng's have 10: one lookup decodes nearly every literal and
  length code.
- **Tables built by doubling.** A dynamic block's tables are built as libdeflate builds them: the codes
  walked in the bit-reversed order the stream holds them in, the root table doubled by a copy of itself
  each time the length grows, rather than each entry written at every index it covers. On records of
  800 bytes, a block's header and tables take longer than decoding its content.
- **Short distances on vectors.** A match from 1 to 7 bytes back repeats the distance's bytes in a
  16-byte pattern made with one byte shuffle, as zlib-ng's `chunkmemset` does.
- **Streams through the same loop.** `ZlibStreamDecoder` keeps zlib-ng's state machine for the headers,
  the blocks' boundaries and the ends of the input and of the destination, and decodes a block's body
  with the fast loop, given the window as the content before the destination: a match that reaches
  back past the destination's start copies from the window 32 bytes at a time. The window takes only
  what each call wrote, once.

## Performance

AMD Ryzen 9 7950X (x64), Windows 11, .NET 11.0.0, one thread, in the zlib format. Native is the zlib-ng
2.2.5 .NET ships, through `ZLibEncoder.TryCompress` and `ZLibDecoder.TryDecompress`, which set up and
end a stream at every call; managed is a `ZlibCompressor` and a `ZlibDecompressor` kept from call to
call. Each × is the managed throughput divided by the native one, paired round by round: above 1.00 is
faster.
[`bench/results/x64/zlib-levels.md`](https://github.com/Evariops/ManagedCompressions/blob/main/bench/results/x64/zlib-levels.md)
has every level's figures, with their intervals, and those against zlib-ng 2.3.3, the latest, built from
its sources with its AVX2 and AVX-512 code.

### Compression

Both sides write the same bytes. silesia.tar is one 211 MB stream; the JSON records are zstd's 500
records of about 800 bytes, a stream each.

| Level | Ratio | silesia.tar, native MB/s | managed MB/s | × | JSON records, native MB/s | managed MB/s | × |
|--:|--:|--:|--:|--:|--:|--:|--:|
| 1 | 2.25 | 339 | 374 | **1.10×** | 282 | 326 | **1.16×** |
| 2 | 2.82 | 218 | 230 | 1.05× | 109 | 111 | 1.01× |
| 4 | 3.01 | 147 | 159 | 1.08× | 96.7 | 105 | 1.08× |
| 6 | 3.08 | 91.6 | 99.8 | 1.09× | 88.3 | 102 | **1.15×** |
| 9 | 3.14 | 39.2 | 46.8 | **1.16×** | 80.9 | 93.7 | **1.15×** |

The ratio is silesia.tar's. On the file cut into 64 KiB pages, a stream each, compression is 1.01 to
1.16× as fast. Against zlib-ng 2.3.3: 1.01 to 1.10× on silesia.tar, 1.01 to 1.13× on its pages, and 1.03
to 3.23× on the JSON records.

### Decompression

| | Level | Native, MB/s | Managed, MB/s | × |
|:--|--:|--:|--:|--:|
| **silesia.tar**, one stream | 1 | 1008 | 1132 | **1.13×** |
|  | 6 | 1179 | 1333 | **1.14×** |
|  | 9 | 1246 | 1387 | **1.11×** |
| **silesia.tar**, 64 KiB pages | 1 | 1032 | 1161 | **1.12×** |
|  | 6 | 992 | 1139 | **1.14×** |
|  | 9 | 1074 | 1225 | **1.14×** |
| **500 JSON records** of 800 bytes | 1 | 930 | 1195 | **1.29×** |
|  | 6 | 432 | 521 | **1.20×** |
|  | 9 | 430 | 533 | **1.24×** |

Against zlib-ng 2.3.3, decompression is 1.20 to 1.40× as fast.

### Streams

In the gzip format, on 1 MiB every 16 MiB of silesia.tar (13.6 MB), against .NET 11's `GZipEncoder`,
`GZipDecoder` and `GZipStream`. The encoders and decoders are given 64 KiB at a time, into 64 KiB of
room; the streams are written 64 KiB at a time, and read through `CopyTo` or 80 KiB at a time, all in
memory. The managed side writes the same bytes. Each speed is the best of seven runs after a warm-up,
the mean of two processes; the level is the one the content was compressed at.

| Level | Encoder, native MB/s | managed MB/s | × | Writing, native MB/s | managed MB/s | × |
|--:|--:|--:|--:|--:|--:|--:|
| 1 | 341 | 367 | 1.08× | 339 | 369 | 1.09× |
| 6 | 92.3 | 106 | **1.15×** | 91.6 | 107 | **1.16×** |
| 9 | 41.3 | 47.5 | **1.15×** | 40.7 | 47.7 | **1.17×** |

| Level | Decoder, native MB/s | managed MB/s | × | `CopyTo`, native MB/s | managed MB/s | × | `Read`, native MB/s | managed MB/s | × |
|--:|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| 1 | 911 | 1008 | **1.11×** | 948 | 1042 | 1.10× | 761 | 878 | **1.15×** |
| 6 | 983 | 1099 | **1.12×** | 1024 | 1155 | **1.13×** | 834 | 998 | **1.20×** |
| 9 | 985 | 1147 | **1.17×** | 1049 | 1202 | **1.15×** | 808 | 980 | **1.21×** |

## Tests

The tests check the compressor and the decoder against zlib-ng 2.2.5, the library .NET ships in
`System.IO.Compression.Native`. The compressor must write zlib-ng's stream byte for byte at every level,
strategy, window and memory level, in the three formats, on ten kinds of data of 0 bytes to 300 KB, fit
or refuse the destinations zlib-ng fits or refuses, and its streams must decode back. The decoder must
decode every stream zlib-ng writes, and give truncated, damaged and random streams zlib-ng's verdict and
reason.

The stream encoder and decoder are driven as .NET 11 drives zlib-ng, with random pieces of input and of
room, flushes and resets, and must give zlib-ng's status, counts and bytes at each call; on .NET 11, those
of .NET's own encoders and decoders too. `ZlibCompressionStream` must write the bytes .NET's
`DeflateStream`, `ZLibStream` and `GZipStream` write, at every level and with every option, and read
what they read, read by read and copy by copy, from underlying streams that give a few bytes at a time,
seekable or not, on streams damaged, cut short, followed by other bytes or by more gzip members: the same
counts, bytes and exceptions, and the underlying stream left at the same place.

A compressor, an encoder or a decoder kept from stream to stream, or made on memory other arrays left
dirty, must give what a new one gives on clean memory: the same bytes, and for a decoder the same bytes
in the whole destination, past the content too. The fuzzing runs the comparisons with zlib-ng, call by
call for the stream encoder and decoder, with each buffer against an inaccessible memory page.
