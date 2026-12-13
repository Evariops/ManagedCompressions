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
| `Lz4Block` | one block | **read as more of the block** |

The first four behave like .NET's `BrotliDecoder.TryDecompress`: you can hand them a buffer larger than
the data.

An LZ4 block is the exception to watch. It records neither its length nor an end mark, so
`Lz4Block.Decompress` and `Lz4Block.TryDecompress` read to the end of their source, as lz4's
`LZ4_decompress_safe` does. Store the block's length beside it and slice the source to that length, or
write an LZ4 frame, which marks its own end.

## Truncated and empty streams

A decompressing stream (`ZstdStream`, `Lz4Stream`, `BrotliCompressionStream`, `XzStream`, `LzmaStream`,
`ZlibCompressionStream`) throws `InvalidDataException` when its underlying stream ends in the middle of
the data. .NET's `GZipStream`, `DeflateStream` and `ZLibStream` end quietly instead. Every read after
the first failure throws again, with the same message, so a truncated stream is never mistaken for a
complete one.

An underlying stream with no bytes at all reads as empty, as it does with `GZipStream` and
`BrotliStream`. The `xz`, `gzip` and `zstd` programs refuse an empty file.

## Maximum compressed length: `int` or `long`

A compressor that writes into a span in one call (`ZstdCompressor`, `Lz4Compressor`, `BrotliCompressor`,
`ZlibCompressor`) returns its bound as an `int`, as `BrotliEncoder` does. It throws
`ArgumentOutOfRangeException` for a source whose bound would not fit.

The encoders, and the compressors of frames and files, whose output can outgrow a span (`ZstdEncoder`,
`Lz4Frame`, `Lz4FrameCompressor`, `Lz4FrameEncoder`, `XzCompressor`), return a `long`, as .NET 11's
`ZstandardEncoder` and `ZLibEncoder` do.

## Degree of parallelism

A `MaxDegreeOfParallelism` of 0 or less means `Environment.ProcessorCount`, and 1 means the calling
thread alone. .NET's `ParallelOptions` differs: it takes -1 for no limit and refuses 0.

## Names

The Brotli package avoids the names `System.IO.Compression` already uses. Its stream is
`BrotliCompressionStream` rather than `BrotliStream`, and its piecewise codecs are `BrotliStreamEncoder`
and `BrotliStreamDecoder` rather than `BrotliEncoder` and `BrotliDecoder`, so both namespaces can be
imported in the same file.
