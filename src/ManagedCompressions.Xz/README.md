# ManagedCompressions.Xz

XZ and LZMA compression and decompression for .NET, in fully managed C#: the
[`.xz` format](https://tukaani.org/xz/xz-file-format.txt) 1.2.1, the files of the `xz` program and of
`.tar.xz` archives, with LZMA2 and every filter the format defines; the legacy `.lzma` files; and raw
LZMA1 and LZMA2, for 7z and ZIP.

- It contains no native code: no bundled library and no P/Invoke, so it runs wherever .NET runs on a
  little-endian processor, and it is compatible with trimming and Native AOT.
- Its compressors write the bytes liblzma 5.8.5 writes, one-shot, streaming and on several threads
  (`lzma_stream_buffer_encode`, `lzma_stream_encoder`, `lzma_stream_encoder_mt`), at every preset,
  0 to 9 and extreme, with any LZMA2 options and every check, so the ratios are xz's.
- It accepts and refuses the files liblzma 5.8.5 does (`lzma_stream_decoder` with `LZMA_CONCATENATED`),
  and `LastError` names the check that failed. The tests compare it with liblzma on xz-utils' own test
  files, on files liblzma writes with every check, filter and layout of blocks, and on hundreds of
  thousands of corrupted and truncated ones.
- One call reads a whole file into a destination that is also its dictionary: it allocates nothing,
  whatever the file declares. `XzDecoder` and `XzStream` read files of any size as they arrive, in a
  window bounded by the dictionary size a block declares, up to a limit of yours. A warm decompressor
  or decoder allocates nothing at all.

ManagedCompressions.Xz is an independent implementation of the format. It is not affiliated with the
XZ Utils project.

## Requirements

ManagedCompressions.Xz targets .NET 10 (`net10.0`) and .NET 11 (`net11.0`). Its one dependency is
System.IO.Hashing, for CRC32.

```sh
dotnet add package ManagedCompressions.Xz
```

## Usage

### Compression

```csharp
using ManagedCompressions.Xz;

var compressor = new XzCompressor(preset: 6);                     // 0 to 9, xz's; reuse it, it keeps its tables
byte[] xz = new byte[XzCompressor.GetMaxCompressedLength(data.Length)];
compressor.Compress(data, xz, out _, out int xzLength);
```

`XzCompressionOptions` takes the preset, `Extreme` (`-e`), the check (CRC64 by default, as xz's; none,
CRC32, SHA-256), and `Lzma2`, an `LzmaOptions` that replaces the preset: the dictionary size, `lc`, `lp`,
`pb`, the mode, the nice length, the match finder and its depth, as liblzma's `lzma_options_lzma`.
`LzmaOptions.FromPreset` gives a preset's, to change from. `Filters` takes up to three filters before LZMA2,
`XzFilter.X86()` to `XzFilter.RiscV()` and `XzFilter.Delta(distance)`, as xz's `--x86` to `--delta`. The file is one stream of one block, both its
sizes in its header, as `lzma_stream_buffer_encode` writes it. Compressing takes at most the memory
liblzma's encoder takes, about 94 MiB at presets 5 and 6 and 674 MiB at preset 9, of which the window
and the trees (76 and 608 MiB) grow with the input: a small one takes the hash tables, 16 and 64 MiB.
Presets 1 to 3, whose searches keep more of their hash chains at hand, take up to twice liblzma's past
256 KiB of input: 17, 33 and 64 MiB.
`XzStream` and `LzmaStream` keep the codecs they create for the next streams, up to preset 6.

### On several threads

```csharp
var compressor = new XzCompressor(preset: 6);
byte[] xz = new byte[XzCompressor.GetMaxCompressedLength(data.Length, compressor.BlockSize)];
int xzLength = await compressor.CompressAsync(data, xz);           // xz -T0's file

var decompressor = new XzDecompressor();
int length = await decompressor.DecompressAsync(xz.AsMemory(0, xzLength), content);
```

`CompressAsync` writes the bytes of liblzma's multithreaded encoder, `lzma_stream_encoder_mt`, which `xz`
uses by default since 5.6: the content cut into blocks of `BlockSize`, three times the dictionary and at
least 1 MiB (at most 1 GiB, where liblzma has no cap) unless `XzCompressionOptions.BlockSize` says otherwise, each compressed on the thread pool
with both its sizes in its header, whatever the number of threads. Its bound is the one that takes the
block size: `GetMaxCompressedLength(length)`, for `Compress`, may be too small for it. Each thread takes the memory of a
compressor. `DecompressAsync` goes through the file on the calling thread, its headers, indexes and
footers checked as `Decompress` checks them, and leaves the blocks whose headers declare both sizes,
those of `xz -T` and `CompressAsync`, to the thread pool, each decoded into its place in the destination;
a block without sizes is decoded where it is met. Its content and its verdicts are `Decompress`'s, which
it turns into exceptions.

On silesia.tar (212 MB) and 32 threads (Ryzen 9 7950X), the same bytes as liblzma 5.8.5's:

| | Preset 1 (blocks of 3 MiB) | Preset 6 (blocks of 24 MiB) |
|:--|--:|--:|
| `CompressAsync` | 357 MB/s | 24.0 MB/s |
| liblzma, 32 threads | 320 MB/s | 25.0 MB/s |
| `DecompressAsync` | 1,785 MB/s | 804 MB/s |
| `Decompress` | 117 MB/s | 133 MB/s |

### Decompression

```csharp
byte[] file = File.ReadAllBytes("data.xz");
XzDecompressor.TryGetUncompressedLength(file, out long length);   // from the indexes: a claim
byte[] content = new byte[length];

var decompressor = new XzDecompressor();                           // reuse it
OperationStatus status = decompressor.Decompress(file, content, out int consumed, out int written);
```

`Decompress` reads the whole source as a file: one stream or several, with the padding the format allows
between and after them, as the `xz` program reads a file. It returns:

| Status | When | `LastError` |
|:--|:--|:--|
| `Done` | the file is decoded; `consumed` is the source's length, `written` the content's | `None` |
| `NeedMoreData` | the source ends inside a stream | `Truncated` |
| `DestinationTooSmall` | the content does not fit | `DestinationTooSmall` |
| `InvalidData` | the file is not valid `.xz` | the check that failed |

Unless it returns `Done`, it reports 0 bytes consumed and written: call again with the whole file, or a
larger destination. `TryGetUncompressedLength` reads the size of the content from the end of the file,
the footer and the index of each stream: a claim, checked for nothing but the CRC32 of the fields it
reads, so allocate from it only up to a limit of your own.

### Streams

```csharp
using (var xz = new XzStream(File.Create("data.xz"), CompressionLevel.Optimal))   // preset 6
{
    input.CopyTo(xz);
}

using (var xz = new XzStream(File.OpenRead("data.tar.xz"), CompressionMode.Decompress))
using (var tar = new TarReader(xz))
{
    // ...
}
```

`XzEncoder` compresses piece by piece, the bytes of liblzma's `lzma_stream_encoder` for the same calls:
`Compress` is `LZMA_RUN` (`LZMA_FINISH` with `isFinalBlock`), `Flush` `LZMA_SYNC_FLUSH` and `FlushBlock`
`LZMA_FULL_FLUSH`; its blocks carry no sizes in their headers. liblzma refuses `LZMA_SYNC_FLUSH` with a
branch filter: `Flush` then ends the block. With a `BlockSize`, `XzEncoder` and `XzStream` write the bytes of
`lzma_stream_encoder_mt` instead, blocks with both sizes in their headers, which `DecompressAsync` and
`xz` decode on several threads: a block is gathered whole, then compressed, and `Flush` ends it. With
`XzCompressionOptions.MaxDegreeOfParallelism` above 1 (`BlockSize` then defaulting to liblzma's), the
blocks compress on the thread pool while the next ones gather, `xz -T` for content that does not fit in
memory: the same bytes, a write waiting only once twice that many blocks are in flight, each holding its
content, its output and, while it compresses, a compressor.

`XzDecoder` decodes piece by piece, with `OperationStatus` calls shaped as System.IO.Compression's
decoders: `Done` at the end of each stream, and again after stream padding, where the input may end;
`NeedMoreData` when it has taken the whole source inside a stream; `DestinationTooSmall` with more
content to come; `InvalidData`, with `LastError`. Each LZMA2 chunk decodes whole into a window: the
dictionary a block declares and half as much again, 2 MiB at least, or the block's declared size when
smaller. A block declaring a dictionary over `XzDecompressionOptions.MaxDictionarySize`, 128 MiB by
default and 1 GiB at most, is refused (`DictionaryTooLarge`), as liblzma refuses a stream over its memory
limit. With `XzDecompressionOptions.MaxDegreeOfParallelism` above 1, `XzDecoder` and `XzStream` gather
each block whose header declares both sizes, those of `xz -T`, and decode it on the thread pool while
the next ones arrive, as liblzma's `lzma_stream_decoder_mt` does; the content comes out in its order,
and a block without sizes decodes on the calling thread. The blocks in flight hold at most
`MaxParallelMemory` (512 MiB by default) of compressed bytes and content; a larger block decodes on the
calling thread. The verdicts are those of one thread: a block that fails is decoded again there.
Unless a block sent to the pool is decoded by the time `XzStream` looks, the stream reads on before it
gives the block's content, so on several threads such a block may not be read live: over a connection,
it then waits for the writer's next bytes, as `lzma_stream_decoder_mt` does under the usual loop. Read a connection whose writer has a `BlockSize` on
one thread (`docs/conventions.md`, "Reading live").

### `.lzma` files

```csharp
using (var lzma = new LzmaStream(File.Create("data.lzma"), CompressionLevel.Optimal))   // preset 6
{
    input.CopyTo(lzma);
}

var decompressor = new LzmaDecompressor();
LzmaDecompressor.TryGetUncompressedLength(file, out long length);   // when the header declares it
OperationStatus status = decompressor.Decompress(file, content, out int consumed, out int written);
```

The `.lzma` format (LZMA_Alone), LZMA Utils' before `.xz`, is a header of 13 bytes, the LZMA properties,
the dictionary size and the content size, then one LZMA stream: no check, no blocks. `LzmaEncoder` and
`LzmaStream` write the bytes of liblzma's `lzma_alone_encoder`, an unknown size and the end of payload
marker, with a preset or an `LzmaOptions`; the format has no flush. `LzmaDecompressor` (a whole file, the
destination as its dictionary), `LzmaDecoder` (piece by piece) and `LzmaStream` read what liblzma's
`lzma_alone_decoder` reads: a known size, the end of payload marker, or both. Data after the file's end is
refused (`TrailingData`), as the `xz` program refuses it. `LzmaDecoder` keeps a window of the dictionary
and half as much again, up to `MaxDictionarySize`, and decodes a symbol at a time while it holds more than
20 bytes of input; with fewer, it tries them as the file's end, and undoes the try when they are not.
Prefer `.xz` for new files: it checks its content, and stores what does not compress.

### Raw LZMA1 and LZMA2

```csharp
var encoder = new LzmaRawEncoder(LzmaRawFormat.Lzma1, LzmaOptions.FromPreset(6), endMarker: false);
byte[] properties = encoder.Properties.ToArray();                  // 5 bytes, for the container
encoder.Compress(data, output, out _, out int written, isFinalBlock: true);

var decoder = new LzmaRawDecoder(LzmaRawFormat.Lzma1, properties, uncompressedSize: data.Length);
decoder.Decompress(output.AsSpan(0, written), content, out int consumed, out int length);
```

For whoever writes or reads a container around them, 7z's LZMA and LZMA2 coders or ZIP's method 14:
`LzmaRawEncoder` writes the bytes of liblzma's `lzma_raw_encoder`, and its `Properties` as
`lzma_properties_encode` writes them (LZMA1: 5 bytes, LZMA2: 1); LZMA1 ends with the end of payload marker
unless asked not to, LZMA2 with a zero, and LZMA2 flushes (`LZMA_SYNC_FLUSH`). `LzmaRawDecoder` accepts and
refuses what `lzma_raw_decoder` does, piece by piece: LZMA1 of an unknown size, ended by the marker, or of a
known size, the marker allowed after it; LZMA2. It takes nothing past the data's end, which the container
reads on from `consumed`.

### Options

```csharp
var decompressor = new XzDecompressor(new XzDecompressionOptions
{
    IgnoreChecks = true,              // liblzma's LZMA_IGNORE_CHECK: the blocks' checks go unverified
    RejectUnsupportedChecks = true,   // refuse a check ID the format reserves, which liblzma skips
    MaxDictionarySize = 64 << 20,     // XzDecoder and XzStream: the largest dictionary a block may declare
});
```

## Performance

On an Apple M4 Pro (arm64, macOS) and an AMD Ryzen 9 7950X (x64, Linux), .NET 11, against liblzma 5.8.5
built from xz-utils' sources through its buffer calls, the same bytes on both sides
([arm64](https://github.com/Evariops/ManagedCompressions/blob/main/bench/results/arm64/levels.md) and
[x64](https://github.com/Evariops/ManagedCompressions/blob/main/bench/results/x64/linux/levels.md) results).
liblzma is built with Apple clang under macOS, and with GCC under Linux, as distributions generally ship it.
The arm64 figures are 0.6.0's. **The x64 ones predate 0.6.0**, whose decoder is faster, and have yet to be
measured again.

| | | Preset 0 | 1 | 3 | 6 | 9 |
|:--|:--|--:|--:|--:|--:|--:|
| Compression, silesia.tar | arm64 | **1.21×** | **1.25×** | **1.41×** | **1.13×** | **1.18×** |
|  | x64 | **1.42×** | **1.25×** | 1.08× | 1.01× | 1.01× |
| Compression, 64 KiB pages | arm64 | **1.28×** | **1.23×** | **1.16×** | 0.96× | 0.96× |
|  | x64 | **1.44×** | **1.19×** | **1.21×** | 1.03× | **1.35×** |
| Decompression, silesia.tar | arm64 | **1.14×** | **1.17×** | **1.18×** | **1.17×** | **1.18×** |
|  | x64 | 0.67× | 0.66× | 0.66× | 0.66× | 0.67× |
| Decompression, 64 KiB pages | arm64 | **1.15×** | **1.15×** | **1.16×** | **1.14×** | **1.14×** |
|  | x64 | 0.67× | 0.67× | 0.67× | 0.66× | 0.71× |

**Decompression runs at two thirds of liblzma's speed** on x64, where GCC and Clang compile the decoder
liblzma has in assembly. MSVC does not: against a liblzma it built, under Windows, the same decoder runs
at 0.90 to 0.93× on silesia.tar.

A compressor keeps its tables from one input to the next, where `lzma_stream_buffer_encode` makes and
clears them at every call: on records of 800 bytes, compression runs 1.9× to 8.6× as fast on arm64, and 1.7×
to 22× on x64. The decoder
decodes the bits of a literal, a length or a distance without branches, one after the other rather than in
a loop, the next symbol's kind being the only guess the processor makes, and the CRC-64 folds 64 bytes a
step by carry-less multiplications (PCLMULQDQ, PMULL).

## What it reads

- **Streams**: one or several, concatenated, with stream padding (multiples of four zero bytes) between
  and after them.
- **Checks**: none, CRC32, CRC64 and SHA-256, verified. The IDs the format reserves have a size and no
  algorithm: liblzma skips them unverified, and so does the decompressor unless told to refuse them.
- **Blocks**: with and without their sizes in the header, as `xz` writes them single-threaded and
  multithreaded. The sizes a header declares must be the sizes of the block.
- **Filters**: LZMA2, alone or after delta and the eight branch filters (x86, PowerPC, IA-64, ARM,
  ARM-Thumb, SPARC, ARM64, RISC-V), with their start offsets, in chains of up to four.
- **The index** of each stream, verified against the blocks in constant memory, as liblzma's
  `lzma_index_hash` does: the count, the sums of the sizes, and a SHA-256 of the records in order.

Not read: lzip's `.lz`; one-shot inputs over 2 GiB
(`XzStream` and `LzmaStream` read them).

## Where it differs from liblzma

Into a destination too small for the content, the decompressor stops where it finds no room, and so
does liblzma, which decodes the next LZMA symbol first, with its checks, as the decompressor does. In a
block with a branch filter, liblzma decodes on, up to 32 bytes, into the filter's buffer: corrupt data
there makes it refuse the file (`LZMA_DATA_ERROR`) where the decompressor reports no room.
