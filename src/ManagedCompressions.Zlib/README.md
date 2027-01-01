# ManagedCompressions.Zlib

DEFLATE ([RFC 1951](https://www.rfc-editor.org/rfc/rfc1951)), zlib ([RFC 1950](https://www.rfc-editor.org/rfc/rfc1950))
and gzip ([RFC 1952](https://www.rfc-editor.org/rfc/rfc1952)) for .NET, in fully managed C#.

- It contains no native code: no bundled library and no P/Invoke, so it runs wherever .NET runs on a
  little-endian processor in a 64-bit process, and it is compatible with trimming and Native AOT.
- Its compressor writes streams of its own, which zlib, zlib-ng and .NET read back, at every level from 0
  to 9, every strategy, window and memory level: from level 2 on as dense as zlib-ng's within 0.7 %, and
  denser by about a sixth at level 1.
- Its decompressor accepts and refuses the streams zlib-ng's `inflate` does, the zlib .NET 10 and .NET 11
  ship, and reports why it refuses one with zlib-ng's own reason.
- It decodes 1.5 times as fast as zlib-ng on large streams on arm64 and 1.0 to 1.2 times on x64, and 1.25 to
  1.8 times on small ones ([Speed](#speed)).
- `CompressAsync` compresses one content on several threads, into one ordinary stream: 2.5 to 4.1 times
  as fast as zlib-ng on four threads.
- Its stream decoder takes a stream in pieces of any size, into destinations of any size, with the same
  content and verdict as the whole stream; its stream encoder and `ZlibCompressionStream` write and read
  what .NET's `DeflateStream`, `ZLibStream` and `GZipStream` read and write.
- A warm codec, one-shot or streaming, allocates nothing; a stream takes its codec from a pool.

ManagedCompressions.Zlib is an implementation of its own, written from the RFCs. zlib-ng is its oracle:
the tests and the fuzzing call the library .NET ships and compare its verdicts, never its code. It is
not affiliated with the zlib or zlib-ng projects.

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

var compressor = new ZlibCompressor(level: 6, ZlibFormat.Gzip);   // reuse it: it keeps its tables and buffers

byte[] stream = new byte[ZlibCompressor.GetMaxCompressedLength(content.Length, ZlibFormat.Gzip)];
OperationStatus status = compressor.Compress(content, stream, out int consumed, out int written);
```

`Compress` compresses the whole source into one stream per call. It returns `Done`, or
`DestinationTooSmall` when the stream does not fit, with nothing counted as consumed or written; a
destination of `GetMaxCompressedLength` bytes rules that out. `TryCompress(source, destination, out
written)` is the same call, false when the stream does not fit.

| Parameter | Range | Default |
|:--|:--|:--|
| `level` | 0 (stored) to 9 (densest) | 6, zlib's and .NET's |
| `windowLog` | 8 (256 bytes) to 15 (32 KiB): a zlib header records it, and no match reaches farther | 15 |
| `strategy` | `Default`, `Filtered` (matches of 5 bytes or fewer written as literals), `HuffmanOnly`, `RunLengthEncoding` (matches at a distance of 1 only), `Fixed` (the fixed codes for every block not stored) | `Default` |
| `ZlibCompressionOptions.MemoryLevel` | 1 to 9: a hash table of 2^(level+7) entries, or 2^(level+8) from the compression level 4 on, 64 Ki at most, twice at level 9 | 8 |

The streams are the compressor's own, not zlib-ng's bytes. What it guarantees is that zlib, zlib-ng and
.NET read them back: the tests decode every stream they write with zlib-ng, with .NET's `DeflateStream`,
`ZLibStream` and `GZipStream` and with `ZlibDecompressor`, and check that its codes are all complete and
that no match reaches past the window. A gzip header holds no name and no time, and the operating system
255 (unknown), so that the bytes do not depend on the machine: a compressor writes the same stream for the
same content and parameters, whatever it compressed before. Another version of the package may write
another stream: compare the contents, not the compressed bytes.

Levels 1 to 3 take the longest match they find at once, level 1 from a single candidate; levels 4 to 9
wait a byte for a longer one, as RFC 1951 describes, and level 9 a second byte, looking at more of the
earlier places as the level grows; from level 6 on, they also take matches of three bytes, from a table of the last place of each
three bytes, when they are near enough for their distance to cost less than three literals. Each block of 16,384 symbols is written in the shortest of DEFLATE's three forms, to the bit.

A compressor is not thread-safe: use one per thread.

`CompressAsync` compresses one content on several threads, into one ordinary stream:

```csharp
int length = await compressor.CompressAsync(content, stream, maxDegreeOfParallelism: 4);   // without a degree, one thread per processor
```

It cuts the content into sections of 256 KiB and compresses them on the thread pool. A section's matches
reach back into the one before it, and each section but the last ends on a byte, as a flush does: every
decoder reads the stream as it reads those of `Compress`. The stream is the same whatever the degree and
the machine, but not the bytes `Compress` writes; it is as small within 0.2 % on large content, and up to
1 % larger on some contents of a few sections. A destination of `GetMaxCompressedLength` bytes always
holds it; one too small throws `ArgumentException`.
Up to 256 KiB of content, and at level 0, it does what `Compress` does, on the calling thread. Each thread
takes the memory of a compressor, 470 KiB, 720 KiB at level 9, which the compressor keeps for its next call.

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

After a status other than `Done`, the counts are 0: call again with the whole stream or a larger
destination. The destination may hold content decoded until then, and the bytes past the content may be
overwritten.

The status says what to do next; `decompressor.LastError` says why, naming the check that refused the
stream as zlib-ng's `inflate` names it in its message (`ZlibError.InvalidDistanceTooFarBack` for "invalid
distance too far back", and so on). It is `ZlibError.None` after a call that returns `Done`. Where a
stream breaks several rules, it is the first one in the stream's order, and a code is checked before
the room it needs, as zlib-ng checks them.

`TryDecompress(source, destination, out written)` answers as .NET 11's `TryDecompress`: true when the source
is one whole stream and it decodes. They differ on an empty content, which needs no room: it decodes into
an empty destination, where .NET's returns false whatever the source.

Like .NET's decoders, it takes no preset dictionary (a zlib stream that asks for one is refused with
`ZlibError.NeedDictionary`), and a gzip stream is one member.

A decompressor is not thread-safe: use one per thread.

### Streaming

```csharp
var decoder = new ZlibStreamDecoder(ZlibFormat.Gzip);   // reuse it after Reset: it keeps its tables and history buffer

OperationStatus status = decoder.Decompress(nextBytes, destination, out int consumed, out int written);
```

`ZlibStreamDecoder` decodes a stream as it arrives, into destinations of any size, and keeps the last
32 KiB of content for the matches of the calls after. Each call decodes as much as the source and the
destination allow:

| status | meaning |
|---|---|
| `Done` | The stream has ended, its trailer checked. It took the stream up to its last byte and nothing after it; the calls after return `Done` and take nothing, until `Reset`. |
| `NeedMoreData` | The source is taken, even the start of a code it could not finish, which it keeps: hand it the bytes that follow. |
| `DestinationTooSmall` | The destination is full and the content goes on: hand it the rest of the source again, with more room. |
| `InvalidData` | The stream is not valid; `LastError` says why. The calls after return it again, until `Reset`. |

Whatever the pieces and the rooms, the content and the verdict are those of the whole stream: zlib-ng's,
with zlib-ng's reason. A call that needs more input or room takes or writes something, unless its
source or its destination is empty; a stream's end, trailer included, needs no room. A decoder holds
96 KiB.

```csharp
var encoder = new ZlibStreamEncoder(level: 6, ZlibFormat.Gzip);   // reuse it after Reset

status = encoder.Compress(piece, destination, out consumed, out written, isFinalBlock: false);
status = encoder.Flush(destination, out written);   // everything so far, decodable, ending on a byte
status = encoder.Compress(lastPiece, destination, out consumed, out written, isFinalBlock: true);
```

`ZlibStreamEncoder` compresses a stream given in pieces, with the statuses of .NET 11's encoders:
`Done` once the piece is taken (and with `isFinalBlock`, the stream written to its end),
`DestinationTooSmall` when the destination filled first, to call again with the rest of the piece.
`Flush` writes a sync flush, as zlib's `Z_SYNC_FLUSH`: what is written up to it decodes up to it, and
the matches after reach back across it. The encoder gathers its input and searches it once its buffer
is full, at a flush or at the end, so that the stream does not depend on how the pieces cut the
content: pieces of a byte give the stream of a single piece. After `Reset`, the next stream is a new
encoder's. An encoder holds 600 KiB with the default level, window and memory level, 850 KiB at level 9.

### Streams

`ZlibCompressionStream` is a managed `DeflateStream`, `ZLibStream` and `GZipStream` in one, the format
`ZlibFormat` names: it compresses what is written to it, or decompresses what it reads, synchronously or
asynchronously, with no size limit.

```csharp
using System.IO.Compression;
using ManagedCompressions.Zlib;

using (var output = new ZlibCompressionStream(file, CompressionLevel.Optimal, ZlibFormat.Gzip))   // or ZlibCompressionOptions
{
    input.CopyTo(output);
}

using var reader = new ZlibCompressionStream(compressedFile, CompressionMode.Decompress, ZlibFormat.Gzip);
reader.CopyTo(destination);   // InvalidDataException for an invalid or truncated stream
```

- Writing, `Flush` is a sync flush, and disposing ends the stream, even when nothing was written to it.
  `CompressionLevel` maps as .NET maps it: `NoCompression` 0, `Fastest` 1, `Optimal` 6, `SmallestSize` 9.
- Reading, a read returns as soon as it has content. One of less than 64 KiB decodes up to 64 KiB, the
  rest for the next ones, so that reads of a hundred bytes go about as fast as large ones. A gzip stream
  may hold several members, read as one content; what follows the last member and does not begin
  another, zeros that pad a block or other data, ends the stream, as with gzip and `GZipStream`. Invalid
  data throws `InvalidDataException`, with zlib-ng's reason, and so does a stream the underlying stream
  ends inside, where .NET's streams end quietly. Once the stream has ended, a seekable underlying stream
  is moved back to just after it.
- A stream takes its encoder or decoder from a pool the library keeps, with options or not, and gives it
  back, reset, once disposed of: a stream per request reuses the tables of the streams before rather
  than allocate its own, and allocates only itself, 80 bytes. Its buffers come from the shared array
  pool. A stream per payload of 1 KB writes 1.35 times as fast as `GZipStream` and reads 1.66 times as
  fast.
- One operation at a time, synchronous or asynchronous: another one meanwhile, on any thread, throws
  `InvalidOperationException`.

## How it works

- **The compressor.** A hash of four bytes picks the last positions that share it, side by side rather than
  in a chain, whose every link is a load that waits on the one before: a bucket of two or four at levels 2
  and 3; from level 4 on, a row of 16, one line of cache, each position with a byte more of its hash above
  it, so that one vector comparison leaves the few that are in the window and worth a look. Level 9 has rows
  of 32 for a hash of seven bytes too, where the longer matches are not crowded out by those of four. The
  positions in the tables are
  shifted from stream to stream by more than the window, so that what an earlier stream left is always too
  far back to be taken and nothing is cleared between streams.
- **Level 1** has a loop of its own: one position for each hash of six bytes, the next position read and
  hashed before the current one's bytes are compared, as whether they match is a branch no processor
  predicts. Its table holds 16 bits a position, so that it stays in the L1 cache, and is cleared for each
  stream, in a size for its content: 1 KiB for a message of 200 bytes, 16 KiB at most up to 16 KiB of
  content, 32 KiB past it. A stream that begins with a short flush takes a larger one if it goes on.
- **A block's codes.** The code lengths of a block come from Moffat and Katajainen's in-place calculation of a
  minimum-redundancy code (1995), limited to 15 bits as the JPEG standard's annex K.3 limits its codes. Level 1
  neither sorts the symbols nor builds a tree: a symbol's length comes from its share of the block, each
  multiplied by what makes the code complete, found in a few passes over the frequencies, eight at a
  time. Its streams are about a thousandth longer for it, and up to a hundredth on a few hundred bytes. The
  literals before a match, whose number no processor predicts either, are written without a branch on it up
  to three.
- **Tables.** A prefix code decodes through a table indexed by the next 10 bits of the stream (8 for
  distances), and for the longer codes, subtables indexed by the bits after them. The table of a dynamic
  block is filled only as far as its longest code needs, then copied onto itself: a block of a few
  hundred bytes, whose codes rarely pass 8 bits, fills a few hundred entries rather than a thousand. The
  codes of each length are counted 32 at a time by vector compares, so that building the tables of a
  block takes 200 to 600 ns.
- **The fast loop.** Far from the ends of the source and of the destination, the decoder reads the stream
  eight bytes at a time into a 64-bit buffer, takes up to three literals per refill, and looks up the
  next code before copying a match, so that the lookup does not wait on the copy. A match copies in
  steps of 16 or 32 bytes; one whose distance is under 16 bytes repeats a 16-byte pattern made by a byte
  shuffle, stored without reading back what it has just written.
- **The stream decoder** runs the same loops, on the same tables. It reads the stream as items taken
  whole or not at all: a block's header, a dynamic block's code lengths (kept and read again from their
  start when the source ends inside them), a literal, a length with its distance; a match that does not
  fit is copied as far as it does and resumed. A match that reaches before the destination copies from
  the history first.
- **Near the ends**, one item at a time: a literal, or a length and its distance, decoded once all of its
  bits have arrived, then written if there is room, a match that overlaps itself copied in pieces that
  double.

## Speed

### On arm64

Apple M4 Pro, .NET 11.0.1, macOS; one thread; `bench/ManagedCompressions.Bench`, its results in
[`bench/results/arm64/levels.md`](https://github.com/Evariops/ManagedCompressions/blob/main/bench/results/arm64/levels.md),
with the code after 0.6.0, faster there than 0.6.0. A codec kept from record to record against zlib-ng, the zlib .NET ships, each stream set up and
ended in its call. × is the managed speed over zlib-ng's.

| | Content | Level 1 | Level 2 | Level 4 | Level 6 | Level 9 |
|:--|:--|--:|--:|--:|--:|--:|
| Compression | silesia.tar, one stream | 1.74× | 1.04× | 1.19× | 1.19× | 1.38× |
|  | silesia.tar in streams of 64 KiB | 1.61× | 1.14× | 1.14× | 1.09× | 1.27× |
|  | GitHub's JSON records | 1.89× | 2.34× | 2.24× | 1.99× | 1.88× |
| Decompression | silesia.tar, one stream | 1.49× | 1.51× | 1.53× | 1.53× | 1.55× |
|  | silesia.tar in streams of 64 KiB | 1.48× | 1.50× | 1.51× | 1.52× | 1.53× |
|  | GitHub's JSON records | 1.66× | 1.78× | 1.80× | 1.79× | 1.78× |

The sizes are those of the tables below: the compressor writes the same streams on every machine.

### Compression

AMD Ryzen 9 7950X (x64), .NET 11.0.1, Linux; one thread; `bench/ManagedCompressions.Bench`, its
results in [`bench/results/x64/linux/levels.md`](https://github.com/Evariops/ManagedCompressions/blob/main/bench/results/x64/linux/levels.md).
A `ZlibCompressor` kept from record to record against zlib-ng, the zlib .NET ships, each stream set up
and ended in its call as .NET 11's `TryCompress` does. × is the managed speed over zlib-ng's; the sizes
are the ratios, zlib-ng's first. **The speeds of this section but level 1's predate 0.6.0**, which compresses
this content faster at every level, and have yet to be measured again; the ratios are up to date.

| Content | Level 1 | Level 2 | Level 4 | Level 6 | Level 9 |
|:--|--:|--:|--:|--:|--:|
| silesia.tar, one stream | 1.41× (2.252 → 2.712) | 0.87× (2.815 → 2.862) | 0.89× (3.014 → 3.018) | 0.93× (3.075 → 3.079) | 0.91× (3.136 → 3.133) |
| silesia.tar in streams of 64 KiB | 1.36× (2.202 → 2.642) | 0.90× (2.740 → 2.773) | 0.85× (2.902 → 2.910) | 0.89× (2.953 → 2.969) | 0.91× (3.008 → 3.014) |
| GitHub's JSON records | 1.36× (2.488 → 2.988) | 1.79× (3.097 → 3.126) | 1.79× (3.131 → 3.135) | 1.46× (3.154 → 3.154) | 1.70× (3.179 → 3.189) |

From level 2 on, the streams are as small as zlib-ng's within 0.7 % (levels 7 and 8), at 0.85 to 0.93 times its speed on
large content, and 1.5 to 1.8 times on small records, which zlib-ng sets up its tables for each time.
Level 1 searches more than zlib-ng's, which writes the fixed codes only: 17 % smaller, and 1.36 to 1.41 times as
fast. The same machine under Windows gave 0.94 to 1.08 times zlib-ng's speed on large content from
level 2 on ([results](https://github.com/Evariops/ManagedCompressions/blob/main/bench/results/x64/zlib-levels.md)).

On several threads, `CompressAsync` against zlib-ng, which compresses a stream on one: the files of
silesia as one content of 212 MB, on a virtual Xeon at 2.8 GHz with 4 cores, .NET 11.0.1, Linux. ×, over
`ZLibStream`'s speed, is the median of four rounds, of two at level 9; the last column compares the ratios,
zlib-ng's first.

| Level | `Compress` | 2 threads | 3 threads | 4 threads | Ratio |
|:--|--:|--:|--:|--:|--:|
| 1 | 0.82× | 1.22× | 1.89× | 2.54× | 2.252 → 2.735 |
| 6 | 1.19× | 2.16× | 3.28× | 4.12× | 3.075 → 3.078 |
| 9 | 0.97× | 1.86× | 2.76× | 3.68× | 3.136 → 3.133 |

A content of 1 MiB, four sections, goes 1.7 times as fast at level 1 and 2.4 times at levels 6 and 9 on
four threads.

### Decompression

AMD Ryzen 9 7950X (x64), .NET 11.0.0, Windows 11; one thread. Streams written by zlib-ng at the level
given, in the zlib format, decoded by `ZlibDecompressor.TryDecompress` kept from stream to stream, and by
zlib-ng through `inflateInit2`, `inflate` and `inflateEnd` on each stream, as .NET 11's `TryDecompress`
calls it. The best of seven rounds after warming up. × is the managed speed divided by zlib-ng's.

| Content | Level 1 | Level 6 | Level 9 |
|:--|--:|--:|--:|
| silesia.tar (211 MB), one stream | 1.04× | 1.19× | 1.16× |
| silesia.tar in streams of 64 KiB | 1.17× | 1.15× | 1.17× |
| JSON records of 4 KiB | 1.25× | 1.41× | 1.34× |
| JSON records of 800 bytes | 1.63× | 1.62× | 1.62× |
| text records of 300 bytes | 1.59× | 1.62× | 1.60× |

Against a zlib-ng stream kept and reset with `inflateReset2` rather than created for each record, the
small records go 1.34 to 1.51 times as fast. Into a destination of exactly the content's size, the
decoder runs its careful loop over the last few hundred bytes: 0 to 10 % slower on these records.

Streaming, silesia.tar as one gzip stream through `ZlibStreamDecoder`, and through zlib-ng's `inflate`
kept from call to call, both given pieces and rooms of the same size:

| Pieces and rooms | Level 1 | Level 6 | Level 9 |
|:--|--:|--:|--:|
| 64 KiB | 1.12× | 1.05× | 1.02× |
| 4 KiB | 0.96× | 0.95× | 0.90× |

In rooms of 4 KiB, the careful loop decodes the last bytes of each, less than 1 % of the content.
`ZlibCompressionStream` gives the decoder rooms of 64 KiB and more, whatever the size of its reads. These
streaming tables, and `CompressAsync`'s, have yet to be measured on arm64.

## Security

See [SECURITY.md](https://github.com/Evariops/ManagedCompressions/blob/main/SECURITY.md): the decoders
read and write nothing outside the spans they are given, and their memory does not depend on the input.
