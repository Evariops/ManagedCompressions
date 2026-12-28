# Security guarantees

The decoders are built to read untrusted data. This page sets out what they guarantee, what they do not,
and where they depart from the specifications. To report a vulnerability, see
[SECURITY.md](../SECURITY.md).

## In short

- **A corrupt or hostile input produces an error, never anything worse.** No crash, no hang, and no read
  or write outside the buffers you pass.
- **No decoder allocates whatever the input asks for.** Memory is bounded by the format and by limits
  you set, and a window grows with the content, not with the size the input declares for it.
- **What a codec did before never affects what it does next.** A reused codec produces what a new one
  would.
- **A refusal is final.** A decoder that refused its input refuses everything after it until you reset it.

## Corrupt input is refused

Each decoder refuses what its reference library refuses. Where a method returns `OperationStatus`, a
refusal is `InvalidData`.

**Zstandard**

- `ZstdDecompressor.Decompress` refuses every frame libzstd refuses, including a block over RFC 8878's
  size limit.
- `ZstdDecoder.Decompress` refuses the streams libzstd's streaming decoder refuses, including a window
  larger than the decoder's `MaxWindowLog`. An offset past the frame's window is refused once it reaches
  further than the content the decoder still holds. Below that, it is decoded, to that content: libzstd
  refuses or decodes such an offset depending on how the input is cut. When a single call holds the
  whole frame and room for its declared content, the frame is decoded in one pass into that room, as
  libzstd does.

**Brotli**

- `BrotliDecompressor.Decompress` refuses every stream brotli 1.1.1 refuses. If the meta-blocks declare
  more content than the destination holds, it returns `DestinationTooSmall` before decoding them.

**LZ4**

- `Lz4Block.TryDecompress` returns false, and `Lz4Block.Decompress` throws `InvalidDataException`, for a
  literal or match past either end, an offset of zero or before the start, and a block that does not end
  with literals.
- `Lz4Block.TryDecompressPartial` stays within both buffers as they do, but judges only what it reads: it
  stops once the destination is full, and a source cut short may give the content before the cut and
  return true. Compare `bytesWritten` with the length expected.
- `Lz4FrameDecoder.Decompress` refuses every frame lz4's `LZ4F_decompress` refuses, with the same error
  in `LastError`. It also refuses any block `Lz4Block` refuses, a match that reaches before the content
  and its dictionary, and a block that decodes to more than the frame's block size. A frame whose blocks
  hold more than its declared content size is refused at the first block past it, before that block's
  content goes out, as lz4 does since 1.12.0.

**XZ**

- `XzDecompressor.Decompress` refuses every file liblzma 5.8.5's `lzma_stream_decoder` refuses, and
  names the failed check in `LastError`. If the content does not fit, it returns `DestinationTooSmall`
  without decoding past the destination's end.
- `XzDecoder.Decompress` refuses every stream liblzma's streaming decoder refuses, however the stream
  arrives. It also refuses a block that declares a dictionary over the decoder's `MaxDictionarySize`
  (`DictionaryTooLarge`).
- `LzmaDecompressor.Decompress` and `LzmaDecoder.Decompress` refuse every `.lzma` file liblzma's
  `lzma_alone_decoder` refuses, and data after the file, as the `xz` program does.
  `LzmaRawDecoder.Decompress` refuses the raw data `lzma_raw_decoder` refuses.

**zlib**

- `ZlibDecompressor.Decompress` refuses every raw DEFLATE, zlib or gzip stream zlib-ng's `inflate`
  refuses, with zlib-ng's reason in `LastError`. That includes a zlib stream that needs a preset
  dictionary. If the content does not fit, it returns `DestinationTooSmall` without writing past the
  destination's end.
- `ZlibStreamDecoder.Decompress` refuses the same streams with the same reason, however the stream
  arrives and whatever the size of each destination.

**Streams**

The decompressing streams (`ZstdStream`, `BrotliCompressionStream`, `Lz4Stream`, `XzStream`,
`LzmaStream`, `ZlibCompressionStream`) throw `InvalidDataException` for anything their decoder refuses,
and for an underlying stream that ends in the middle of a frame, stream or file. .NET's `DeflateStream`,
`ZLibStream` and `GZipStream` end quietly in that case. An underlying stream with no bytes at all reads
as empty, as it does with .NET's streams.

## A refusal is final

A streaming decoder (`ZstdDecoder`, `BrotliStreamDecoder`, `Lz4FrameDecoder`, `XzDecoder`,
`LzmaDecoder`, `LzmaRawDecoder`, `ZlibStreamDecoder`) that has refused its input refuses every call
after it. It takes nothing and writes nothing, whatever it is given, until it is reset.

A decompressing stream throws again on every read after the first failure, and gives out nothing more.
A truncated stream is never decoded a second time from where the cut left it.

The tests check this on all six streams, at every possible cut of their input and for any number of
reads after it. The fuzzers check it on each streaming decoder after each refusal they reach.

## Memory stays bounded

No codec, decoder or compressor, reads or writes outside the spans it is given, whatever their sizes.
What a decoder allocates is bounded whatever its input declares: by the format's block size, by the
window, up to a limit you choose where the format allows windows larger than 16 MiB, and by the
dictionary you pass. Its output is bounded by the destination you pass. A one-shot decoder has no window
of its own: the destination is its window.

What each decoder holds, at most:

| Decoder | Memory |
|:--|:--|
| `ZstdDecompressor` | a block's literals and sequences, under 2 MiB, and a copy of a dictionary passed as bytes; the destination is its window. `DecompressAsync` on several threads holds as much for each frame decoded at once, 15 MiB at most for a frame decoded on several, and the places of the frames, under 1% of the source and the destination, however many there are |
| `ZstdDecoder` | the same, a block, and a window that grows with the content, up to the one the frame declares and two blocks: a larger declaration than `ZstdDecompressionOptions.MaxWindowLog` (128 MiB by default) is refused. While it grows, the window before it as well. It is kept from one frame to the next, until 128 frames in a row needed a third of it at most |
| `BrotliDecompressor` | its prefix codes: at most 256 of each kind, a few megabytes whatever the stream's size; the destination is its window |
| `BrotliStreamDecoder` | the same, a few pieces of 64 KiB of input, and a history that grows with the content: at most 64 MiB for the largest window (16 MiB), 32 MiB for the others. The meta-block being read has its room at once, up to 32 MiB for the 16 MiB of input it may declare. RFC 7932 has no larger window, and no option lowers this |
| `Lz4FrameDecoder` | a block, a 128 KiB window, and what a block decodes to, at most 255 times its compressed size: 8.2 MiB for frames of 4 MiB blocks, 16.2 MiB for legacy frames (read only on request) |
| `XzDecompressor`, `LzmaDecompressor` | LZMA's probabilities, 28 KiB, whatever the file declares; the destination is their dictionary |
| `XzDecoder`, `LzmaDecoder`, `LzmaRawDecoder` | a window that grows with the content, up to the dictionary declared plus half as much again, or plus 2 MiB if that is more: at most 192 MiB with the default `XzDecompressionOptions.MaxDictionarySize` (128 MiB); a larger declaration is refused |
| `ZlibDecompressor` | its decode tables, 32 KiB, whatever the stream; the destination is its window |
| `ZlibStreamDecoder` | its decode tables, 64 KiB of history for DEFLATE's farthest distance of 32 KiB, and up to 320 bytes of a block header split across calls |

The `Lz4FrameDecoder` holds what its blocks need as their bytes arrive, not what the frame declares.
`XzDecompressor` verifies each index against its stream's blocks in constant memory.

A window grows with the content, and a small input may hold a large content: 4 KiB of blocks that repeat
one byte fill the 128 MiB of a `ZstdDecoder`. Where many decoders read untrusted data at once, set a
lower `MaxWindowLog`.

`XzDecoder` also holds a 64 KiB chunk of input. On several threads it holds the blocks in flight, at
most `XzDecompressionOptions.MaxParallelMemory` together (512 MiB by default), counted as the shared
array pool hands out their buffers, rounded up to the power of two above what each block declares. It
waits for the oldest block before another would exceed that budget, and decodes a block too large for
the budget alone, on the calling thread, in its window.

## Calls are isolated

A codec kept from call to call and from frame to frame produces what a new one would. A decoder gives
the same content and the same verdict, and an encoder writes the same bytes, so the same size. This
holds for:

- codecs you keep yourself;
- the codecs the streams (`ZstdStream`, `BrotliCompressionStream`, `Lz4Stream`, `XzStream`,
  `ZlibCompressionStream`, `LzmaStream`) take from the pool all streams of the process share;
- the workers of the parallel codecs;
- the compressor `Lz4Block.Compress` keeps for each thread.

On several threads, what one call of an `XzDecoder` gives out depends on which blocks are decoded by
then, and so does the content it gives out before a refusal found at the end of the input. It never
depends on what came before.

Nothing a codec produces comes from memory it did not write in the same call: arrays rented from the
shared array pool, arrays allocated without clearing, the stack (every library but LZ4's, which keeps no
buffer there, skips clearing its locals), or what your destination held before. Past `bytesWritten`, a
decoder may leave bytes in your destination, but only bytes from the input and the content.

A dictionary's history is its content. An offset that reaches into the header of a zstd-format
dictionary is corrupt.

The tests check each of these properties for every public API, and check that they fail on code changed
to break them. The fuzzers check them too (`isolation-decompress`, `isolation-compress`).

## Threads

The codecs are not thread-safe: use one per thread or per operation. What the libraries share, the
streams' pools and a prepared `ZstdDictionary`, serves many threads at once.

A stream runs one call at a time, synchronous or asynchronous. A second call meanwhile, on any thread,
throws `InvalidOperationException` rather than run the codec twice at once. A stream disposed of during
a call leaves that call its codec and buffers, which then never go back to the pools.

A parallel codec given up half-way, by a reset, a refusal or the disposal of its stream, waits for its
workers before it returns their buffers to the shared array pool.

A `BrotliStreamEncoder` or a `BrotliStreamDecoder` whose call throws, for want of memory, throws
`InvalidOperationException` from every call after it until `Reset`. What that call took and wrote is lost:
the same bytes given again would be in the content twice.

An `XzEncoder` whose call throws refuses every call after it until `Reset`. An `XzStream` then leaves
the file it was writing without its end, so the decoders refuse a file a failure cut short rather than
read it as complete. An `XzDecoder`, `LzmaDecoder` or `LzmaRawDecoder` whose call throws, out of memory,
does the same: the content that call had decoded is lost, and the decoder does not go on past it. So does
an `LzmaEncoder` or an `LzmaRawEncoder`, which would otherwise write some of the content twice.

A thread interrupted (`Thread.Interrupt`) while an `XzEncoder` or an `XzDecoder` waits for its workers
gets the `ThreadInterruptedException` out of that call, which counts as one that threw. The codec first
waits for the workers to end. `Reset` waits for them too, does its work, and leaves the thread interrupted.

A `ZstdEncoder` or a `ZstdDecoder` whose call throws, for want of memory for example, refuses every call
after it until `Reset` as well: what the call took and wrote is lost, and a frame that went on without it
would read as complete.

An `Lz4FrameEncoder` or an `Lz4FrameDecoder` whose call throws, for want of memory, throws
`InvalidOperationException` from every call after it until `Reset`: the call that threw could not say
what it had taken and written.

## Platforms

The libraries run in 64-bit processes on little-endian processors, and throw
`PlatformNotSupportedException` anywhere else. Their codecs read the formats' fields in the processor's
byte order, and compare pointers moved by lengths the input declares, which 32-bit addresses could wrap
around past a buffer's end.

## Where the decoders depart from the specifications

These inputs break a specification and are decoded anyway:

| Input | Specification | Reference | Here |
|:--|:--|:--|:--|
| Zstandard Huffman codes of 12 bits | RFC 8878 caps them at 11 | libzstd decodes them | decoded |
| A Zstandard table of Huffman weights that names a weight over 11 no stream uses | RFC 8878 (4.2.1) has no such weight | libzstd 1.6.0 decodes it | decoded |
| A Zstandard FSE table description that runs past its input, or that has a single symbol | RFC 8878 (4.1.1) allows neither | libzstd 1.6.0 decodes them | decoded |
| A Zstandard frame whose content size field is 2^64-1 | a size no content has | libzstd 1.6.0 takes it for a frame that declares none | the same |
| An offset past a Zstandard frame's window, the frame decoded in one pass | RFC 8878 bounds offsets by the window | libzstd 1.6.0 decodes it | decoded, to the frame's own content |
| LZ4 blocks that break the end-of-block rules: five literals at the end, the last match 12 bytes before it | the format asks encoders to follow them | lz4 refuses some, depending on its build and on the room it decodes into | decoded when every literal and match lies within bounds |
| DEFLATE's length code 284 with extra bits of 31, meaning a length of 258 | RFC 1951 gives 258 to code 285 alone | zlib-ng decodes it | decoded |

Everywhere else the decoders are at least as strict as their references, and stricter in places: an
LZ4 match at offset zero, which lz4 copies from whatever its output holds, is refused. The tests compare
the decoders with libzstd 1.6.0, with zstd's educational decoder, which follows RFC 8878 rather than
libzstd, with brotli 1.1.1, lz4 1.12.0, liblzma 5.8.5, and zlib-ng.

## What is not guaranteed

**A declared content size is a claim.** `ZstdDecompressor.TryGetFrameContentSize` and
`Lz4Frame.TryGetFrameInfo` read it from the header without checking it.
`XzDecompressor.TryGetUncompressedLength` reads it from the indexes and checks only their CRC32, and
`LzmaDecompressor.TryGetUncompressedLength` reads it from the header. Allocate from these values only up
to a limit you choose.

**Integrity depends on a checksum.** A checksum is verified whenever the data has one: a Zstandard
frame's, an LZ4 frame's (of its blocks and of its content), an `.xz` block's, a zlib stream's Adler-32, a
gzip member's CRC-32, and a gzip header's CRC-16. Without one, a corruption that leaves the data valid
decodes to wrong content. Zstandard and LZ4 frames may omit their checksums, an `.xz` stream may have no
check, and the LZ4 block format, Brotli and raw DEFLATE have none at all. No format authenticates
anything: protecting against tampering needs a MAC or a signature around the compressed data.

**Secrets are not kept apart within one input.** Compressing a secret together with data an attacker
controls, in the same input or stream, can reveal the secret through the compressed size (CRIME,
BREACH). Only separate calls and streams are isolated from each other. Nothing here runs in constant
time.

**Compression costs grow with the level and the input.** A service that lets an untrusted party choose
either has to bound them itself. What the compressors hold, once they have compressed an input larger
than their window; a smaller input takes less:

| Compressor | Memory |
|:--|:--|
| `ZstdCompressor` | its level's tables: 1 MiB at level 1, 2 MiB at level 3, 9 MiB at level 9 (11 MiB without AVX2), 82 MiB at level 19, 706 MiB at level 22. A larger `WindowLog` and long-distance matching add to it. `CompressAsync` on several threads holds as much for each worker, and the jobs in flight |
| `ZstdEncoder` | the same and its window: 2 MiB at level 1, 4 MiB at level 3, 13 MiB at level 9 (15 MiB without AVX2), 90 MiB at level 19, 834 MiB at level 22 |
| `BrotliCompressor`, `BrotliStreamEncoder` | with the default window, 4 MiB: under 2 MiB at qualities 0 and 1, 43 MiB at 4, 89 MiB at 9, 165 MiB at 11. With the largest, 16 MiB: 106 MiB at quality 4, 155 MiB at 9, up to 380 MiB at 10 and 11 |
| `Lz4Compressor` | 48 KiB up to level 1, 384 KiB at levels 2 to 9, 448 KiB from level 10 |
| `XzCompressor`, `LzmaEncoder`, `LzmaRawEncoder` | at most what liblzma's encoder takes for the same options: about 94 MiB at presets 5 and 6, 674 MiB at preset 9. The hash tables (16 and 64 MiB) from the start, the rest as the input grows. The `Hc4` match finder, presets 1 to 3's, takes up to twice liblzma's past 256 KiB of input: 17, 33 and 64 MiB |
| `XzEncoder`, `XzStream`, `XzCompressor.CompressAsync` on several threads | the degree's compressors and up to twice the degree's blocks with their output: some 1.5 GiB at preset 6 on 8 threads. The degree bounds it, as it bounds liblzma's `lzma_stream_encoder_mt`; with 0 or less it is the machine's processor count. |
| `Lz4FrameCompressor` | its level's tables and one block, whatever the source's size. On several threads, as much for each |
| `Lz4FrameEncoder` | the same and the blocks it gathers: some 0.5 MiB with 64 KiB blocks, 8.4 MiB with 4 MiB blocks. A destination smaller than `GetMaxCompressedLength` leaves the call's output waiting in the encoder, as large as the call's source at most |
| `ZlibCompressor` | 470 KiB with the default level, window and memory level, and at most 720 KiB, at level 9: its buckets or rows, and a block's symbols. `CompressAsync` holds as much for each thread, up to its degree |
| `ZlibStreamEncoder` | 600 KiB with the defaults, 850 KiB at most: the same, plus 64 KiB input and output buffers |

LZMA dictionaries are capped at 1 GiB (`LzmaOptions.MaxDictionarySize`), the most the decoders accept. A
larger one is refused when it is set, and one a binary-tree match finder cannot index is refused when
the encoder is built, rather than after gigabytes of work.

## How this is checked

The test suite, the fuzzers, the bounds assertions behind the unsafe code, and what CI runs on every pull
request are described in [testing](testing.md).
