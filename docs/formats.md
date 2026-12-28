# Formats and features

What each package reads and writes, what it lets you tune, and what it does not do. For usage, see each
package's README.

All five packages target .NET 10 and .NET 11. They have no dependency, but for the Xz package's on
System.IO.Hashing, for CRC32. They run in 64-bit processes on little-endian processors, which in
practice means x64 and arm64. On 32-bit processes (x86, 32-bit Arm, WebAssembly) and big-endian
processors (IBM Z) their constructors throw `PlatformNotSupportedException`: the codecs compare pointers
that 32-bit addresses could wrap around, and nothing tests them there.

## Zstandard

[`ManagedCompressions.Zstd`](../src/ManagedCompressions.Zstd/README.md)

- **Format:** RFC 8878 frames, and skippable frames.
- **Levels:** -131072 to 22, with libzstd's bytes at each.
- **Dictionaries:** for compression and decompression.
- **Options** (`ZstdCompressionOptions`): the level, the window, the long-distance matcher, and the
  header's flags.
- **Checksum:** XXH64, written on request and always verified.
- **Parallel:** `CompressAsync` writes libzstd's multithreaded frames. `DecompressAsync` decodes several
  frames at once, and a large frame on up to four threads.
- **Streaming:** `ZstdEncoder` writes libzstd's streamed frames. `ZstdDecoder` reads frames of any size,
  in memory bounded by the window. `ZstdStream` does both.
- **Validation:** accepts and refuses what libzstd does.

Not supported: libzstd's finer parameters (strategy, hash and chain logs, target block size).

## LZ4

[`ManagedCompressions.Lz4`](../src/ManagedCompressions.Lz4/README.md)

- **Formats:** the LZ4 block format, which Parquet calls `LZ4_RAW`, and LZ4 frames, the `.lz4` files of
  the `lz4` program, with lz4frame's bytes. Skippable frames too, and legacy frames on request.
- **Levels:** from acceleration 65537 up to level 12, with lz4's bytes at each.
- **Partial decompression:** `Lz4Block.TryDecompressPartial` decodes the first bytes of a block, and stops
  once its destination is full.
- **Dictionaries:** frames only, for compression and decompression.
- **Options:** the level; for frames, lz4frame's preferences (`Lz4FrameCompressionOptions`).
- **Checksums:** none in the block format. A frame has an XXH32 of each block and of its content, both
  written on request and verified.
- **Streaming:** for frames. `Lz4FrameEncoder` writes lz4frame's streamed bytes, `Lz4FrameDecoder` reads
  frames of any size in memory bounded by a block, and `Lz4Stream` does both.
- **Validation:** blocks refuse any literal or match past either end. Frames are accepted and refused as
  lz4frame does, with its error codes.

- **Threads:** `Lz4FrameCompressor` and `Lz4FrameDecoder` share a frame's independent blocks out
  (`MaxDegreeOfParallelism`), and compute its content checksum beside them. The frame's bytes are the same.

Not supported: lz4frame's multithreaded compression of linked blocks, random access within a frame
(`LZ4F_seek`), and writing legacy frames.

## Brotli

[`ManagedCompressions.Brotli`](../src/ManagedCompressions.Brotli/README.md)

- **Format:** RFC 7932 streams, metadata blocks included.
- **Qualities:** 0 to 11, with brotli's bytes at each.
- **Dictionaries:** the format's static dictionary.
- **Options:** the quality, the window (10 to 24 bits), and the mode (generic, text, font).
- **Checksum:** none; the format has none.
- **Streaming:** `BrotliStreamEncoder` writes brotli's streamed bytes. `BrotliStreamDecoder` reads
  streams of any size, in memory bounded by the window and a meta-block. `BrotliCompressionStream` does
  both, and its name does not clash with .NET's `BrotliStream`.
- **Validation:** accepts and refuses what brotli 1.1.1 does, with its error codes.

Not supported: the large window, and shared dictionaries (RFC 9841).

## XZ

[`ManagedCompressions.Xz`](../src/ManagedCompressions.Xz/README.md)

- **Formats:** `.xz` files (format 1.2.1), with concatenated streams and their padding, LZMA2 alone or
  after the delta filter and the eight branch filters. Also `.lzma` files (`LzmaEncoder`,
  `LzmaDecompressor`, `LzmaDecoder`, `LzmaStream`) and raw LZMA1 and LZMA2 (`LzmaRawEncoder`,
  `LzmaRawDecoder`).
- **Presets:** 0 to 9 and extreme, with liblzma's bytes at each.
- **Options:** the preset and the check, or LZMA2's own options (`LzmaOptions`: dictionary, `lc`, `lp`,
  `pb`, mode, match finder, nice length, depth).
- **Checks:** CRC32, CRC64 (the default) or SHA-256, written as you choose, and verified unless you set
  `IgnoreChecks`. Reserved check IDs are skipped as liblzma skips them, or refused on request. Each index
  is verified against its blocks.
- **Parallel:** `CompressAsync` writes the files of `xz -T`, and `DecompressAsync` decodes their blocks
  on several threads.
- **Streaming:** `XzEncoder` writes liblzma's streamed bytes. `XzDecoder` reads files of any size, in
  memory bounded by the dictionary each block declares. `XzStream` does both.
- **Validation:** accepts and refuses what liblzma 5.8.5 does, and names the check that failed.

Not supported: lzip's `.lz` files.

## zlib

[`ManagedCompressions.Zlib`](../src/ManagedCompressions.Zlib/README.md)

- **Formats:** raw DEFLATE (RFC 1951), zlib (RFC 1950) and gzip (RFC 1952). The decoders read one gzip
  member. `ZlibCompressionStream` reads every member, as `GZipStream` does, and ends at data that does
  not begin another.
- **Levels:** 0 to 9, with every strategy, window and memory level. The streams are the package's own,
  not zlib's bytes; zlib, zlib-ng and .NET read them back.
- **Parallel:** `CompressAsync` compresses one content on several threads, into one ordinary stream.
- **Dictionaries:** none. Like .NET's decoders, it refuses a zlib stream that asks for a preset
  dictionary (`ZlibError.NeedDictionary`).
- **Checksums:** a zlib stream's Adler-32 and a gzip member's CRC-32 are verified, and so is the gzip
  header's CRC-16 when it has one.
- **Streaming:** `ZlibStreamEncoder`, `ZlibStreamDecoder`, and `ZlibCompressionStream`, which reads and
  writes what .NET's `DeflateStream`, `ZLibStream` and `GZipStream` do.
- **Validation:** accepts and refuses what zlib-ng's `inflate` does, and gives its reason.

## Everywhere

One-shot calls take inputs of up to 2 GiB, the most a span holds. For more, use the streaming encoders:
`ZstdEncoder`, `BrotliStreamEncoder`, `Lz4FrameEncoder`, `XzEncoder`, `LzmaEncoder`, `LzmaRawEncoder` and
`ZlibStreamEncoder` take inputs of any size, a piece at a time.

For the places where these packages behave differently from `System.IO.Compression`, see
[conventions](conventions.md).
