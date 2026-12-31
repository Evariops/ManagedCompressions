# ManagedCompressions.Lz4

LZ4 compression and decompression for .NET, in fully managed C#: the
[block format](https://github.com/lz4/lz4/blob/dev/doc/lz4_Block_format.md) and the
[frame format](https://github.com/lz4/lz4/blob/dev/doc/lz4_Frame_format.md) (the `.lz4` files of the
`lz4` program, Kafka's and Arrow's LZ4).

- It contains no native code: no bundled library and no P/Invoke, so it runs wherever .NET runs on a
  little-endian processor, and it is compatible with trimming and Native AOT.
- Its compressors write the bytes lz4 1.12.0 writes. Blocks: at every level, from acceleration 65537 to
  level 12. Frames: those of `LZ4F_compressFrame`, and those of `LZ4F_compressBegin`, `LZ4F_compressUpdate`,
  `LZ4F_flush` and `LZ4F_compressEnd` for the same calls, at every level, block size, block mode, with or
  without checksums, content size and dictionary, so the ratios are lz4's.
- Its frame decoder accepts and refuses the frames lz4's `LZ4F_decompress` does, with lz4's error codes,
  but for the two kinds of blocks [below](#where-it-differs-from-lz4).
- A warm compressor, encoder or decoder allocates nothing.

ManagedCompressions.Lz4 is an independent implementation of the formats. It is not affiliated with the lz4
project.

## Requirements

ManagedCompressions.Lz4 targets .NET 10 (`net10.0`) and .NET 11 (`net11.0`), and has no dependency.

```sh
dotnet add package ManagedCompressions.Lz4
```

## Usage

### Blocks

A block holds no size, no end mark and no checksum: store its length and its content's beside it. The
decoder reads to the end of its source, as `LZ4_decompress_safe` does: give it the block alone, sliced to
the length the compressor returned, since bytes after it are read as more of the block. A
[frame](#frames-in-one-call) ends itself: `Lz4FrameDecoder` reads one from a buffer larger than it and
leaves what follows alone, so a frame is the format to write when the length is not kept.

```csharp
using ManagedCompressions.Lz4;

var compressor = new Lz4Compressor(level: 1);   // 1 = LZ4_compress_default, below 1 faster, 2-12 high compression
byte[] block = new byte[Lz4Compressor.GetMaxCompressedLength(data.Length)];
int blockLength = compressor.Compress(data, block);

byte[] content = new byte[data.Length];
Lz4Block.Decompress(block.AsSpan(0, blockLength), content);
```

`Lz4Block.TryDecompressPartial` stops once its destination is full, as `LZ4_decompress_safe_partial` does.
It reads the start of a block without decoding the rest, and a block followed by padding when only the
length of its content is known:

```csharp
// sector: a block, then up to 31 bytes of padding; content: exactly the length of the block's content.
bool read = Lz4Block.TryDecompressPartial(sector, content, out int written) && written == content.Length;
```

Check `written`: a block that holds less, or whose end is missing, may give what it has and return true. And
with bytes after the block, never pass a destination larger than the content: they would be read as more of
it, and may decode to wrong bytes without an error, as with lz4.

### Frames, in one call

```csharp
var compressor = new Lz4FrameCompressor(new Lz4FrameCompressionOptions
{
    Level = 0,                              // lz4's default; 2 to 12 high compression
    ContentChecksum = true,                 // recommended for storage
    WriteContentSize = true,
});
byte[] frame = new byte[compressor.GetMaxCompressedLength(data.Length)];
int frameLength = compressor.Compress(data, frame);

Lz4Frame.TryGetFrameInfo(frame, out Lz4FrameInfo info);   // info.ContentSize: a claim, checked when decoding
var decoder = new Lz4FrameDecoder();
byte[] content = new byte[(int)info.ContentSize!.Value];
OperationStatus status = decoder.Decompress(frame.AsSpan(0, frameLength), content, out _, out _);
```

### Streams

```csharp
using (var lz4 = new Lz4Stream(File.Create("data.lz4"), new Lz4FrameCompressionOptions { BlockSize = Lz4BlockSize.Max4MB, ContentChecksum = true }))
{
    input.CopyTo(lz4);
}

using (var lz4 = new Lz4Stream(File.OpenRead("data.lz4"), CompressionMode.Decompress))
{
    lz4.CopyTo(output);
}
```

`Lz4FrameEncoder` and `Lz4FrameDecoder` are the same codecs as `OperationStatus` calls, shaped as
ManagedCompressions.Zstd's `ZstdEncoder` and `ZstdDecoder`: a frame cut anywhere across calls, decoded
into destinations of any size, frames following each other, skippable frames skipped.

## Options

`Lz4FrameCompressionOptions` are lz4frame's preferences, and their defaults are lz4frame's: blocks of
64 KiB, linked, no checksum, no content size, level 0. The `lz4` program writes linked blocks of 256 KiB
with a content checksum by default since 1.12.0, and wrote independent blocks of 4 MiB before:
`BlockSize = Lz4BlockSize.Max256KB, ContentChecksum = true` writes the same kind of frame.

| Option | lz4frame | Default |
|:--|:--|:--|
| `Level` | `compressionLevel` | 0 |
| `BlockSize` | `blockSizeID` | 64 KiB |
| `IndependentBlocks` | `blockMode` | linked |
| `ContentChecksum` | `contentChecksumFlag` | off |
| `BlockChecksum` | `blockChecksumFlag` | off |
| `WriteContentSize` | `contentSize` | off |
| `DictionaryId`, `Dictionary` | `dictID`, `LZ4F_compressBegin_usingDict` | none |
| `AutoFlush` | `autoFlush` | off |
| `FavorDecompressionSpeed` | `favorDecSpeed` | off |

`Lz4Stream`, compressing, passes each write to the encoder in pieces of at most 1 MiB, each an
`LZ4F_compressUpdate`. `Lz4FrameEncoder` keeps its fast state from frame to frame, as an lz4frame context
does: the small blocks of independent frames at the fast levels depend on it, in lz4 too.

`Lz4FrameDecompressionOptions` give the dictionary, turn off the verification of the block and content
checksums, and read legacy frames (`LegacyFrames`, magic number `0x184C2102`), which the `lz4` program
reads and lz4frame refuses: a legacy frame ends with its stream, before another frame's magic number, or at
a block size of zero (the Linux kernel's end mark).

The content checksum, in a pass of its own, costs as much as LZ4 itself: XXH32 runs at some 10 GB/s and
does not vectorize usefully. `Lz4FrameDecoder` takes its stripes as the blocks decode straight into the
destination instead, in the block decoder's loop, where its multiplications run beside the sequences'
loads and stores: NDJSON in frames of 256 KiB with the checksum decodes at 6,330 MB/s, against 4,500 MB/s
hashing each block after it and 7,900 MB/s without the checksum (one thread, Ryzen 9 7950X, JIT and
Native AOT alike).

### On several threads

`MaxDegreeOfParallelism` (1 by default, 0 for the machine's processor count) lets a call of
`Lz4FrameCompressor` or `Lz4FrameDecoder` take threads of the pool. The bytes, the content and the errors
are those of one thread.

```csharp
var compressor = new Lz4FrameCompressor(new Lz4FrameCompressionOptions
{
    BlockSize = Lz4BlockSize.Max1MB,
    IndependentBlocks = true,
    ContentChecksum = true,
    MaxDegreeOfParallelism = 0,
});
var decoder = new Lz4FrameDecoder(new Lz4FrameDecompressionOptions { MaxDegreeOfParallelism = 0 });
```

- **The blocks**, when they are independent, 256 KiB of content or a block at a time. lz4frame links blocks
  by default, and a linked block needs those before it: set `IndependentBlocks` when compressing, and a
  larger `BlockSize`, since a match no longer reaches into the block before. On silesia.tar, independent
  blocks take 1.4 % more room than linked ones at level 1 and 9.9 % at level 9 in blocks of 64 KiB, the
  default, but 0.2 % and 0.6 % in blocks of 1 MiB.
- **The content checksum**, on a thread of its own, beside the blocks; with linked blocks too, from 4 MiB
  of content. Linked blocks of 4 MiB with it, before the block decoder took the
  stripes: decompression 3,900 → 5,990 MB/s, compression 820 → 910 MB/s at level 1 (Ryzen 9 7950X).
- The compressor needs a destination of `GetMaxCompressedLength`, the decoder the frame in its source and
  room for its content. Elsewhere, and in `Lz4FrameEncoder` and the frames of linked blocks, the blocks stay
  on the calling thread. `Lz4Stream` compresses there too; it reads its source 64 KiB at a time, and shares
  the blocks of a read only when they hold 256 KiB of content, those of content that compresses well.
- The calling thread works too, and does all that no thread of the pool takes up: a busy pool delays
  nothing.
- `Thread.Interrupt` does not cut a call short: the call ends as on one thread, no other thread in its
  memory once it returns, and the interruption is thrown by the thread's next wait.

silesia.tar (212 MB) at level 1 in independent blocks of 1 MiB, on a virtual Xeon with 4 cores (.NET 11),
against lz4frame 1.11.1 on one thread:

| | 1 thread | 2 threads | 3 threads | 4 threads |
|:--|--:|--:|--:|--:|
| Compression | 0.94× | 1.64× | 2.41× | 3.15× (1,609 MB/s) |
| Decompression | 0.99× | 1.89× | 2.73× | 3.63× (10,072 MB/s) |
| Compression, content checksum | 1.15× | 1.14× | 2.25× | 3.06× (1,189 MB/s) |
| Decompression, content checksum | 1.86× | 2.13× | 3.87× | 4.17× (4,867 MB/s) |

With a content checksum, the second thread takes the checksum, and the blocks are shared from the third.
Content of 1 MiB in blocks of 64 KiB gains less: 2.0 to 2.5× in compression, 1.9 to 2.1× in decompression,
on 4 threads, without a checksum.

## Performance

### On arm64

Apple M4 Pro, macOS, .NET 11, one thread. × is the managed speed over lz4's: above 1.00 is faster. The figures
are those of the code after 0.6.0. The compressor and lz4's high-compression state are kept from block to block.
The records are 500 of 800 bytes, each a block.

Against lz4 1.11.1, as NativeCompressions 1.3.5 ships it:

| | Level 1 | 2 | 3 | 6 | 9 | 12 |
|:--|--:|--:|--:|--:|--:|--:|
| Compression, silesia.tar, one block | 1.06× | **1.27×** | **1.13×** | **1.11×** | **1.11×** | 1.06× |
| Compression, 64 KiB pages | 1.00× | **1.12×** | **1.10×** | 1.09× | **1.12×** | 1.08× |
| Compression, JSON records | **1.35×** | 1.03× | 0.95× | 0.95× | 0.96× | **1.30×** |
| Decompression, silesia.tar, one block | **1.14×** | **1.16×** | **1.16×** | **1.15×** | **1.16×** | **1.15×** |
| Decompression, 64 KiB pages | **1.14×** | **1.13×** | **1.14×** | **1.13×** | **1.13×** | **1.13×** |
| Decompression, JSON records | **1.39×** | **1.44×** | **1.50×** | **1.46×** | **1.47×** | **1.48×** |

Against lz4 1.12.0 built from its sources with Apple clang 21, which decompresses faster than that build:

| | Level 1 | 2 | 3 | 6 | 9 | 12 |
|:--|--:|--:|--:|--:|--:|--:|
| Compression, silesia.tar, one block | 1.07× | **1.24×** | 1.04× | 1.08× | 1.04× | 1.00× |
| Compression, 64 KiB pages | 1.02× | 1.08× | 1.02× | 1.05× | 1.05× | 1.01× |
| Compression, JSON records | **1.35×** | 1.03× | 0.82× | 0.83× | 0.83× | 1.09× |
| Decompression, silesia.tar, one block | 1.06× | 1.07× | 1.07× | 1.06× | 1.06× | 1.06× |
| Decompression, 64 KiB pages | 1.04× | 1.05× | 1.04× | 1.04× | 1.05× | 1.04× |
| Decompression, JSON records | 1.06× | 1.03× | 1.03× | 1.03× | 1.04× | 1.03× |

Levels 3 to 9 are slower than lz4 on small records. The x64 figures, and what lies behind these, are on the
[performance page](https://github.com/Evariops/ManagedCompressions/blob/main/docs/performance.md#lz4).

## Where it differs from lz4

The block decoder departs from lz4's `LZ4_decompress_safe` on two kinds of blocks, by design, and so does
the frame decoder:

- **The end-of-block rules.** The format asks encoders to end a block with five literals, and to start
  its last match twelve bytes before its end. lz4 refuses some blocks that break them, depending on how it
  was built and on the room it decodes into. This decoder decodes such a block when every literal and match
  lies within its bounds.
- **A match at offset zero.** lz4 copies it from whatever its output holds. This decoder refuses it: the
  content would depend on the destination's previous bytes.

Everything else in a frame (its header, block sizes, checksums, content size, end mark) is judged as
`LZ4F_decompress` judges it, with the same error (`Lz4FrameDecoder.LastError`). A frame whose blocks
hold more than its declared content size is refused at the first block past it, as lz4 does since 1.12.0
(earlier versions refuse it at the end mark, all its content given out).

Not supported: lz4frame's multithreaded compression of linked blocks (`nbWorkers`), random access within a frame
(`LZ4F_seek`), and writing legacy frames.

## Security

See the repository's [SECURITY.md](https://github.com/Evariops/ManagedCompressions/blob/main/SECURITY.md).
A frame decoder holds what its blocks need as their bytes arrive, not what the frame declares: a block,
gathered, and a window of 128 KiB and what a block decodes to; 8.2 MiB at most (16.2 MiB for legacy
frames, read only on request).
