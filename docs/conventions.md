# Conventions

The five packages follow the same rules wherever they can. This page lists the rules where they differ
from `System.IO.Compression`, or where .NET leaves the behavior unspecified.

## Data after the end of a frame

What happens to bytes that follow the compressed data in a buffer depends on the format and on the
method.

| Decoder | Reads | Bytes after the data |
|:--|:--|:--|
| `ZstdDecompressor` | the first frame | left alone; `bytesConsumed` says where the frame ended |
| `BrotliDecompressor` | the first stream | left alone; `bytesConsumed` says where the stream ended |
| `ZlibDecompressor.Decompress` | the first stream | left alone; `bytesConsumed` says where the stream ended |
| `Lz4FrameDecoder` | the first frame | left alone |
| `ZlibDecompressor.TryDecompress` | one stream | not allowed, as in .NET 11's `ZLibDecoder.TryDecompress` |
| `XzDecompressor`, `LzmaDecompressor` | a whole file, every stream of an `.xz` file and its padding | not allowed |
| `Lz4Block.Decompress`, `Lz4Block.TryDecompress` | one block | **read as more of the block** |
| `Lz4Block.TryDecompressPartial` | a block, until the destination is full | left alone if the destination is no longer than the content; **read as more of the block** otherwise |

The first four behave like .NET's `BrotliDecoder.TryDecompress`: you can hand them a buffer larger than
the data.

An LZ4 block is the exception to watch. It records neither its length nor an end mark, so
`Lz4Block.Decompress` and `Lz4Block.TryDecompress` read to the end of their source, as lz4's
`LZ4_decompress_safe` does. Store the block's length beside it and slice the source to that length, or
write an LZ4 frame, which marks its own end. If only the content's length is known,
`Lz4Block.TryDecompressPartial` with a destination of exactly that length stops at the end of the block.

A decompressing stream reads its underlying stream to the end, so what matters is what it accepts
after the data:

| Stream | Reads | What follows |
|:--|:--|:--|
| `ZstdStream` | every frame, one after the other | refused, as the `zstd` program refuses it |
| `Lz4Stream` | every frame, one after the other | refused, as the `lz4` program refuses it |
| `XzStream` | every stream of an `.xz` file, and the padding between and after them | refused, as the `xz` program refuses it |
| `LzmaStream` | one `.lzma` file | refused, as the `xz` program refuses it |
| `ZlibCompressionStream`, gzip | every member, one after the other | ends the content, unless it begins another member |
| `ZlibCompressionStream`, zlib and raw deflate | one stream | ends the content |
| `BrotliCompressionStream` | one stream | ends the content |

A stream that refuses throws `InvalidDataException`. .NET 11's `ZstandardStream` ends the content
quietly where `ZstdStream` refuses.

The last three rows end as .NET's `GZipStream`, `ZLibStream`, `DeflateStream` and `BrotliStream` end.
These streams then move a seekable underlying stream back to just after the data, so what follows can
be read from there. .NET 11's streams do the same; .NET 10's leave the underlying stream wherever
their last read ended.

## Truncated and empty streams

A decompressing stream (`ZstdStream`, `Lz4Stream`, `BrotliCompressionStream`, `XzStream`, `LzmaStream`,
`ZlibCompressionStream`) throws `InvalidDataException` when its underlying stream ends in the middle of
the data. .NET's `GZipStream`, `DeflateStream`, `ZLibStream` and `BrotliStream` end quietly instead.
Every read after the first failure throws again, with the same message, so a truncated stream is never
mistaken for a complete one.

An underlying stream with no bytes at all reads as empty, as it does with `GZipStream` and
`BrotliStream`. The `xz`, `gzip` and `zstd` programs refuse an empty file.

## A stream used the wrong way

The calls below throw what they throw on .NET's streams, on .NET 10 and .NET 11.

| Call | Throws |
|:--|:--|
| `Read`, `ReadByte`, `ReadAsync` on a stream that compresses | `InvalidOperationException` |
| `Write`, `WriteByte`, `WriteAsync` on a stream that decompresses | `InvalidOperationException` |
| `CopyTo`, `CopyToAsync` on a stream that compresses | `NotSupportedException` |
| `Flush`, `FlushAsync` on a stream that decompresses | nothing |
| a second operation while one runs, on any thread | `InvalidOperationException` |
| any of these once the stream is disposed of | `ObjectDisposedException` |
| `BaseStream` once the stream is disposed of | `ObjectDisposedException` |
| `Dispose` a second time | nothing |

`CanRead` and `CanWrite` are false once the stream, or its underlying stream, is disposed of. .NET 10's
streams return `null` from `BaseStream` there; .NET 11's throw.

The six streams differ from .NET's on these points:

| Call | The six streams | .NET's |
|:--|:--|:--|
| `BeginRead` on a stream that compresses, `BeginWrite` on one that decompresses | `NotSupportedException` | `InvalidOperationException` |
| a second synchronous operation while one runs | `InvalidOperationException` | not detected by `DeflateStream`, `GZipStream` and `ZLibStream` |
| `Read`, `Write` the wrong way, once the stream is disposed of | `ObjectDisposedException` | `InvalidOperationException` from `DeflateStream`, `BrotliStream` and `ZstandardStream` |
| `ReadAsync` into an empty buffer | returns 0 at once | waits until there is something to read |
| a read after the underlying stream returned 0 bytes | the end is final | asks the underlying stream again |

## Cancellation

`ReadAsync`, `WriteAsync` and `FlushAsync` throw `OperationCanceledException` at once when their token is
cancelled already, whether or not they would have come to the underlying stream, and `CopyToAsync` before
each piece it copies. Such a call has done nothing: the stream goes on with the next one. A deadline on
the token of a read loop therefore holds, whatever the content decompresses to. The work of one call on
the processor, between two calls of the underlying stream, is not interrupted.

A token cancelled while a write of the underlying stream runs is a write that failed: see below.

## Reading live

A stream that decompresses gives what the writer flushed as soon as the bytes of that flush have come,
without asking the underlying stream for more, as zlib, liblz4, libzstd, brotli and liblzma give it. A
request and its reply can then go through compressed streams over a connection.

| Stream | Reading on several threads |
|:--|:--|
| `ZlibCompressionStream`, `BrotliCompressionStream`, `ZstdStream` | not offered: they read live |
| `Lz4Stream` | live: the pool only takes a part of blocks already read, and the content checksum of a read of 4 MiB and more |
| `XzStream` | live, but for the blocks that declare their sizes |

That is the one exception: `XzStream` on several threads (`XzDecompressionOptions.MaxDegreeOfParallelism`
above 1) sends a block that declares its sizes, those of a `BlockSize` or of `xz -T`, to the thread pool.
It gives the block's content at once if the block is decoded by the time it looks, and otherwise reads on
first. Over a connection, that read waits for the writer's next bytes, as liblzma's `lzma_stream_decoder_mt`
does under the usual loop; which of the two happens depends on the threads. Read such a connection on one
thread. `LzmaStream` has nothing to read live: the `.lzma` format has no flush.

## When a call fails in its middle

A compressing stream lets the exception of its underlying stream through, from `Write`, `Flush` or
`Dispose`, a cancellation included. The bytes that write was given may be in the output in part, or not
at all, and the content they stood for is missing for good. So the stream never adds to that output, nor
ends it: every later write and flush throws, and disposing of the stream writes nothing more. Throw the
output away and start again with a new stream. An encoder that throws, because it could not allocate
memory, leaves its stream in the same state.

| After a write of the underlying stream threw | Throws |
|:--|:--|
| `Write`, `Flush`, the failure passed or not | `IOException` |
| `Dispose` | nothing, unless the underlying stream's own disposal does |
| `Dispose` a second time | nothing |

A failure of the underlying stream's own `Flush` loses nothing: the next write or flush of the stream goes
on once the failure has passed. A write refused for its arguments or its content, such as more bytes than
the length given up front, loses nothing either.

The output left behind is cut short. The six streams, and the `zstd`, `lz4`, `brotli`, `xz` and `gzip`
programs, refuse it. .NET's `GZipStream`, `DeflateStream`, `ZLibStream` and `BrotliStream` return the
start of the content and end without an error. An output that nothing reached is empty, and reads as
empty content.

A read whose underlying stream throws loses nothing: the next one asks it again. A decoder that could not
allocate memory loses what it was decoding, and every later read throws `IOException`.

An encoder or a decoder of your own, lent to a stream, can go to the next stream as it is, however the
stream before ended.

Versions up to 0.5.0 ended the output all the same: `Lz4Stream`, `ZstdStream`, `BrotliCompressionStream`,
`LzmaStream`, and `ZlibCompressionStream` in raw DEFLATE could then write a file that read back without an
error and without that content.

## What a stream allocates

A stream that makes its own encoder or decoder takes it from a pool that all streams of the process
share, and gives it back, reset, when it is disposed of. Its buffers come from the shared array pool.
Once the pool holds its codec, a new stream allocates only itself, whatever the size of the content:

| Stream | Bytes allocated per stream |
|:--|--:|
| `ZstdStream` | 144 |
| `Lz4Stream` | 120 |
| `XzStream` | 112 |
| `LzmaStream` | 96 |
| `ZlibCompressionStream` | 80 |
| `BrotliCompressionStream` | 72 |

Each library's tests hold its number. Each stream's remarks say which constructors take from the pool
and what the pool keeps: a codec that holds more than its library's limit is left to the garbage
collector, and the next stream allocates its own. An `XzStream` at the highest presets is one, and a
`ZstdStream` at the highest levels. The pool keeps a few codecs per setting, and no more of all settings
together than one setting may hold: past that, the codecs returned longest ago are let go of first. It
lets go of those no stream took between two gen 2 collections.

A setting keeps a codec for each processor, 2 at least and 16 at most. With 16 processors or more, a
process may therefore hold this much between its streams:

| Library | Of a codec, at most | Of all of them |
|:--|--:|:--|
| `ManagedCompressions.Zstd` | 16 MiB | 256 MiB, encoders and decoders together |
| `ManagedCompressions.Lz4` | 16 MiB | 256 MiB of encoders, and as much of decoders |
| `ManagedCompressions.Brotli` | 48 MiB | 768 MiB of encoders, and 16 decoders, which keep their tables only |
| `ManagedCompressions.Xz` | 24 MiB | 384 MiB of each of four kinds: `XzStream`'s encoders and decoders, and `LzmaStream`'s |
| `ManagedCompressions.Zlib` | 1 MiB | 16 MiB of encoders, and as much of decoders |

Brotli's encoders are the largest. The pool keeps 24 MiB of one at most when 48 for each processor, up to
16, would take more than an eighth of the memory the runtime may use
(`GCMemoryInfo.TotalAvailableMemoryBytes`): under 6 GiB with 16 processors. An allocation that fails does
not have a pool let go of its codecs, so count them in the memory of a container.

## Maximum compressed length: `int` or `long`

A compressor that writes into a span in one call (`ZstdCompressor`, `Lz4Compressor`, `BrotliCompressor`,
`ZlibCompressor`) returns its bound as an `int`, as `BrotliEncoder` does. It throws
`ArgumentOutOfRangeException` for a source whose bound would not fit.

The encoders, and the compressors of frames and files, whose output can outgrow a span (`ZstdEncoder`,
`Lz4Frame`, `Lz4FrameCompressor`, `Lz4FrameEncoder`, `XzCompressor`), return a `long`, as .NET 11's
`ZstandardEncoder` and `ZLibEncoder` do.

## Degree of parallelism

A `MaxDegreeOfParallelism` of 0 or less means `Environment.ProcessorCount`, and 1 means the calling
thread alone. .NET's `ParallelOptions` differs: it takes -1 for no limit and refuses 0. The XZ library
takes a degree over 16,384, the most threads liblzma accepts, for 16,384.

## Names

The Brotli package avoids the names `System.IO.Compression` already uses. Its stream is
`BrotliCompressionStream` rather than `BrotliStream`, and its piecewise codecs are `BrotliStreamEncoder`
and `BrotliStreamDecoder` rather than `BrotliEncoder` and `BrotliDecoder`, so both namespaces can be
imported in the same file.
