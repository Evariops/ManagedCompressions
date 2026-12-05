# ManagedCompressions.Zlib

DEFLATE ([RFC 1951](https://www.rfc-editor.org/rfc/rfc1951)), zlib ([RFC 1950](https://www.rfc-editor.org/rfc/rfc1950))
and gzip ([RFC 1952](https://www.rfc-editor.org/rfc/rfc1952)) for .NET, in fully managed C#.

- It contains no native code: no bundled library and no P/Invoke, so it runs wherever .NET runs on a
  little-endian processor in a 64-bit process, and it is compatible with trimming and Native AOT.
- Its decompressor accepts and refuses the streams zlib-ng's `inflate` does, the zlib .NET 10 and .NET 11
  ship, and reports why it refuses one with zlib-ng's own reason.
- It decodes 1.0 to 1.2 times as fast as zlib-ng on large streams, and 1.25 to 1.6 times on small ones
  ([Speed](#speed)).
- Its stream decoder takes a stream in pieces of any size, into destinations of any size, with the same
  content and verdict as the whole stream.
- A warm decompressor or stream decoder allocates nothing.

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

`TryDecompress(source, destination, out written)` is the same call as .NET 11's `TryDecompress`, true when
the source is one whole stream and it decodes.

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

## How it decodes

- **Tables.** A prefix code decodes through a table indexed by the next 10 bits of the stream (8 for
  distances), and for the longer codes, subtables indexed by the bits after them. The table of a dynamic
  block is filled only as far as its longest code needs, then copied onto itself: a block of a few
  hundred bytes, whose codes rarely pass 8 bits, fills a few hundred entries rather than a thousand. The
  codes of each length are found 16 at a time by vector compares, so that building the tables of a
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

In rooms of 4 KiB, the careful loop decodes the last few hundred bytes of each, 7 % of the content.
arm64 is not measured yet.

## Security

See [SECURITY.md](https://github.com/Evariops/ManagedCompressions/blob/main/SECURITY.md): the decoders
read and write nothing outside the spans they are given, and their memory does not depend on the input.
