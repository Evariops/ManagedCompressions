# ManagedCompressions.Zstd

Zstandard ([RFC 8878](https://www.rfc-editor.org/rfc/rfc8878)) compression and decompression for .NET,
in fully managed C#.

- It contains no native code: no bundled library and no P/Invoke, so it runs wherever .NET runs on a
  little-endian processor, and it is compatible with trimming and Native AOT.
- It writes the same frames as libzstd. At every compression level, ManagedCompressions.Zstd writes
  exactly the bytes that libzstd 1.6.0 writes, with dictionaries, with long-distance matching and in
  multithreaded compression.
- It is fast. On arm64, decompression is 1.2–1.3× as fast as libzstd 1.6.0 on the Silesia corpus, and
  1.35–1.5× on small records. On x64, where libzstd has a hand-written assembly Huffman decoder, it runs at
  0.9× the speed of libzstd 1.6.0. Compression of large inputs runs at about libzstd's speed, from 3 % slower
  to 12 % faster (see [Performance](#performance)).
- A warm compressor or decompressor allocates nothing.

ManagedCompressions.Zstd is an independent implementation of the format. It is not affiliated with the
zstd project or with Meta.

## Requirements

ManagedCompressions.Zstd targets .NET 10 (`net10.0`) and .NET 11 (`net11.0`), and has no dependency.

```sh
dotnet add package ManagedCompressions.Zstd
```

From source, reference `src/ManagedCompressions.Zstd/ManagedCompressions.Zstd.csproj`.

## Usage

### Decompression

```csharp
using System.Buffers;
using ManagedCompressions.Zstd;

var decompressor = new ZstdDecompressor();   // reuse it: it keeps its tables and buffers between frames

if (ZstdDecompressor.TryGetFrameContentSize(frame, out ulong size))
{
    byte[] content = new byte[size];
    OperationStatus status = decompressor.Decompress(frame, content, out int consumed, out int written);
}
```

`Decompress` decodes one whole frame per call:

| status | meaning |
|---|---|
| `Done` | The frame was decoded. `consumed` is its size, so the next frame starts there. |
| `NeedMoreData` | The source ends inside the frame. |
| `DestinationTooSmall` | The content does not fit in the destination. |
| `InvalidData` | The source is not a valid frame. |

After `NeedMoreData` or `DestinationTooSmall`, nothing has been consumed, so call again with the whole
frame or a larger destination. Checksums are verified when a frame has one. A skippable frame decodes
to nothing.

The status says what to do next; `decompressor.LastError` says why, naming the check that refused the
frame: `ZstdError.ChecksumMismatch`, `ZstdError.OffsetTooLarge`, `ZstdError.DictionaryMismatch`, and so
on. It is `ZstdError.None` after a call that returns `Done`.

### Streaming decompression

`ZstdDecoder` decodes frames as their bytes arrive and as room comes for their content. A frame may be
cut anywhere across calls, may declare no content size (as `zstd` writes from a pipe), and may be larger
than any buffer:

```csharp
var decoder = new ZstdDecoder();   // or new ZstdDecoder(dictionary), or with ZstdDecompressionOptions

OperationStatus status = decoder.Decompress(source, destination, out int consumed, out int written);
```

| status | meaning |
|---|---|
| `Done` | A frame ended, and all its content is written. The next call starts the next frame. |
| `NeedMoreData` | The source has been taken whole, inside a frame; its content so far is written. |
| `DestinationTooSmall` | The destination is full, and more content is to come. |
| `InvalidData` | The stream is not valid Zstandard; `decoder.LastError` says why. The decoder refuses every call until `Reset()`. |

Unlike `ZstdDecompressor`, every call keeps what it took: pass on the source after `consumed`, and a new
destination. The decoder holds a window that grows with the content, up to the one the frame declares, and
refuses a frame whose window is larger than `ZstdDecompressionOptions.MaxWindowLog` (27 by default,
128 MiB, as libzstd): a short message takes little memory, whatever window its frame declares. The window
is kept for the next frames, until 128 in a row needed a third of it at most. A call that holds a whole
frame that declares its content size, and room for it, decodes it in place, as `ZstdDecompressor` does,
whatever its window, as libzstd does too. The decoder accepts and refuses what libzstd's
`ZSTD_decompressStream` does.

`ZstdStream` reads Zstandard from another stream through a `ZstdDecoder`, as System.IO.Compression's
`ZstandardStream` does:

```csharp
using var zstd = new ZstdStream(File.OpenRead("data.zst"), CompressionMode.Decompress);
zstd.CopyTo(destination);
```

A read returns as soon as it has content. The end of the underlying
stream ends it between frames; inside a frame, the read throws `InvalidDataException`, as it does for
data that is not Zstandard.

### Compression

```csharp
var compressor = new ZstdCompressor(level: 3);   // from ZstdCompressor.MinLevel (-131072) to MaxLevel (22)

byte[] frame = new byte[ZstdCompressor.GetMaxCompressedLength(content.Length)];
compressor.Compress(content, frame, out _, out int length);   // the frame is frame[..length]
```

`Compress` writes one whole frame per call, and the frame declares its content size. Set
`AppendChecksum = true` to end each frame with a checksum of its content. Level 0 selects
`ZstdCompressor.DefaultLevel`, which is 3.

### Compression options

`ZstdCompressionOptions` takes libzstd's parameters beyond the level. The frames stay libzstd's, byte
for byte, as `ZSTD_compress2` writes them with the same parameters set:

```csharp
var compressor = new ZstdCompressor(new ZstdCompressionOptions
{
    Level = 19,
    WindowLog = 23,            // an 8 MiB window, as HTTP's Content-Encoding: zstd asks (RFC 9659)
    AppendChecksum = true,
});
```

| option | libzstd | what it does |
|:--|:--|:--|
| `Level` | `ZSTD_c_compressionLevel` | the level, as the constructors take it |
| `WindowLog` | `ZSTD_c_windowLog` | the window, from 2^10 to 2^31: how far back a match may reach, and what a decoder must hold; 0 for the level's, which libzstd shrinks to the source in either case |
| `AppendChecksum` | `ZSTD_c_checksumFlag` | a checksum of the content after the last block |
| `LongDistanceMatching` | `ZSTD_c_enableLongDistanceMatching` | null for libzstd's choice (on at level 22 above 64 MiB), true for on, false for off; on, it runs on the optimal parsers only (levels 16 and up), and elsewhere `Compress` throws `NotSupportedException` |
| `WriteContentSize` | `ZSTD_c_contentSizeFlag` | whether the header declares the content size; without it, it holds the window |
| `WriteDictionaryId` | `ZSTD_c_dictIDFlag` | whether the header names a zstd-format dictionary |
| `Dictionary` | `ZSTD_CCtx_refCDict` | as the dictionary constructor takes it, prepared at the level |
| `PreparedDictionary` | `ZSTD_CCtx_refCDict` | a `ZstdDictionary`, shared with other codecs; the frames take its level rather than `Level`; not with `Dictionary` |
| `Experimental` | | as the experimental constructor takes it; not with a dictionary |

### Streaming compression

`ZstdEncoder` compresses content as it arrives, into destinations of any size, as System.IO.Compression's
`ZstandardEncoder` does. Its frames are those libzstd's `ZSTD_compressStream2` writes for the same calls,
byte for byte:

```csharp
var encoder = new ZstdEncoder(level: 3);   // or with ZstdCompressionOptions
encoder.SetSourceLength(length);           // optional: the header then declares the size

// DestinationTooSmall: hand out destination[..written], then call again with what was not consumed.
OperationStatus status = encoder.Compress(chunk, destination, out int consumed, out int written, isFinalBlock: false);
status = encoder.Flush(destination, out written);   // what was gathered ends a block here
status = encoder.Compress(lastChunk, destination, out consumed, out written, isFinalBlock: true);   // the frame ends
```

A streamed frame is not the one-shot frame of the same content. The encoder gathers a block at a time and
compresses each one once it is whole, or at a flush. Unless the size is pledged, by `SetSourceLength` or
by a first call that is also the final one, the frame takes libzstd's parameters for a source of unknown
size, and its header declares no size. The encoder keeps a window of input, the window and a block: 2 MiB
and 128 KiB at the default level, 128 MiB at level 22, where libzstd also turns the long-distance matcher
on. A first call that is final, with room for `GetMaxCompressedLength` of its source, writes the one-shot
frame. Once a frame ends, the next call starts another.

A dictionary in the options is used as libzstd uses a prepared one, decided by the size pledged: a
stream of unknown size attaches it. A stream has no size limit: before its indices pass 3500 MiB, the
encoder corrects them, in the window and in every table, as libzstd does (`ZSTD_reduceIndex`), which
changes no byte.

`ZstdStream` writes Zstandard into another stream through a `ZstdEncoder`, as System.IO.Compression's
`ZstandardStream` does, and writes the same bytes for the same writes and flushes:

```csharp
using (var zstd = new ZstdStream(File.Create("data.zst"), CompressionLevel.Optimal))   // or options, or an encoder
{
    zstd.SetSourceLength(length);   // optional: the frame then declares the size, and holds the content to it
    source.CopyTo(zstd);
}   // disposing ends the frame
```

A write gathers its bytes until they make a block. `Flush` ends a block with what was written so far,
so that it decodes without the rest. Disposing ends the frame, and writes an empty frame when nothing
was written. `CompressionLevel` maps as `ZstandardStream` maps it: `Optimal` to the default level,
`Fastest` to 1, `SmallestSize` to 22, `NoCompression` to the fastest level, -131072, which stores the
content nearly as it is.

A `ZstdStream` created without an encoder or a decoder of yours takes one from a pool the library
keeps, by its settings, and puts it back when disposed of: a stream per request or per file reuses the
tables and buffers of the streams before it instead of allocating some megabytes of its own. The pool
keeps a few codecs per setting (a `ZstdDictionary` among them, but not a dictionary's bytes), none
holding more than 16 MiB and no more of all settings together than of one, the oldest released first,
and releases those left unused between two gen 2 collections.

### Dictionaries

```csharp
byte[] dictionary = File.ReadAllBytes("records.dict");   // trained by `zstd --train`, or any raw content

var compressor = new ZstdCompressor(level: 3, dictionary);
var decompressor = new ZstdDecompressor(dictionary);
```

The dictionary is prepared once, in the constructor, and then used for every frame.
ManagedCompressions.Zstd does not train dictionaries, so use `zstd --train`, or
`ZstandardDictionary.Train` from `System.IO.Compression`.

A `ZstdDictionary` is prepared once and shared, on any number of threads, by every codec given it:
a compressor or a decompressor per request, or one per thread, then takes its tables as they are
instead of copying the dictionary and building them again. The frames are the same bytes.

```csharp
ZstdDictionary prepared = ZstdDictionary.Create(dictionary, level: 3);   // once, for the whole application

var compressor = new ZstdCompressor(prepared);       // the frames take the dictionary's level
var decompressor = new ZstdDecompressor(prepared);
using var zstd = new ZstdStream(output, new ZstdCompressionOptions { PreparedDictionary = prepared });
```

A decompressor can also take the dictionary with each frame, which lets one decompressor serve frames
of any dictionary:

```csharp
var decompressor = new ZstdDecompressor();
OperationStatus status = decompressor.Decompress(frame, content, dictionary, out int consumed, out int written);
```

The dictionary is read in place for the call (copied when it is of 2 KiB or less) and not kept, but
its tables are kept for the next calls that pass the same dictionary. From then on, a frame costs what
it would if the decompressor had been created with the dictionary. Another dictionary rebuilds the
tables without allocating.

### Parallel compression

```csharp
int length = await compressor.CompressAsync(content, frame, maxDegreeOfParallelism: 8);
```

`CompressAsync` cuts the source into jobs and compresses them on the thread pool. It writes the same
frame as libzstd with worker threads (`ZSTD_c_nbWorkers`), so the frame does not depend on the degree
of parallelism. Up to 512 KiB, it writes the same frame as `Compress`.

At the end of each call, `CompressAsync` lets go of the job compressors that hold more than 16 MiB
(some 84 MiB each at level 19, against 12 MiB at level 9), and keeps the others for the next call.

### Parallel decompression

```csharp
int size = await decompressor.DecompressAsync(compressed, content, maxDegreeOfParallelism: 4);
```

`DecompressAsync` decodes one large frame, whatever wrote it, on up to four threads: the calling thread
executes its blocks in order, and the others read them ahead, literals and sequences. More threads add
nothing. Nor do two, for a content of less than 512 KiB or one made of long matches, which decodes at
several GB/s as it is. A checksum is verified on one more thread. Without a degree, the most is the
machine's processor count; 1 keeps the call on its thread.

The files of silesia in one frame, 212 MB, at levels 1, 3 and 9 (x64, a Xeon at 2.8 GHz with 4 cores,
.NET 11.0.1), against one thread and against libzstd, which decodes a frame on one. Each figure is the
median of four runs, on a virtual machine where they differ by up to 20%:

| Threads | Against one thread | Against libzstd 1.6.0 |
|--:|--:|--:|
| 2 | 1.9–2.4× | 1.7–2.2× |
| 3 | 2.6–2.9× | 2.4–2.6× |
| 4 | 2.5–2.9× | 2.4–2.5× |

To decode on more threads, compress a frame per job:

```csharp
var compressor = new ZstdCompressor(3) { JobFrames = ZstdJobFrames.Independent };
int length = await compressor.CompressAsync(content, compressed);

var decompressor = new ZstdDecompressor();
int size = await decompressor.DecompressAsync(compressed.AsMemory(0, length), content, maxDegreeOfParallelism: 8);
```

Each job is then the frame `Compress` writes of its section, with its content size, 0.1% to 0.3% larger
in all on silesia at levels 1 to 9. `DecompressAsync`, `ZstdStream`, the `zstd` tool and libzstd's
`ZSTD_decompress` read the frames to the last; `Decompress` decodes one frame a call, so it returns `Done`
after the first section, and `TryGetFrameContentSize` gives that section's size.

When every frame of a source declares its size, as libzstd's one-shot frames do, `DecompressAsync`
decodes them at once, each into its place. On a Ryzen 9 7950X, independent frames of silesia decode 7.5x
faster on 8 threads than on one at level 1, and 6.9x at level 3.

Errors are those of decoding the frames one after the other, on one thread.

### Threading

Instances are not thread-safe. Use one per thread, or one per concurrent operation.

## Compatibility with libzstd

Decompression follows libzstd 1.6.0's decoding and validation, with one difference: a frame whose Huffman
streams are not consumed to their last bit, as RFC 8878 asks, is always refused here, where some of
libzstd's faster loops let it through. zstd's compressor writes no such frame. The invalid frames that
both decode are listed in
[docs/security.md](https://github.com/Evariops/ManagedCompressions/blob/main/docs/security.md#where-the-decoders-depart-from-the-specifications).

Compression reproduces libzstd 1.6.0's `ZSTD_compress` byte for byte, at every level from -131072 to
22. This covers:

- the nine strategies, from `fast` to `btultra2`
- the pre- and post-block splitters
- the long-distance matching that libzstd turns on at level 22 for sources over 64 MiB

With a dictionary, ManagedCompressions.Zstd writes the frames libzstd writes when the dictionary is
prepared at the same level (`ZSTD_createCDict`, then `ZSTD_CCtx_refCDict`), which is also how the
`ZstandardDictionary` of `System.IO.Compression` uses it. `CompressAsync` reproduces libzstd's
multithreaded compression (zstdmt), dictionaries and long-distance matching included.

### Experimental compression

A compressor created with `ZstdExperimentalOptions` trades libzstd's exact bytes for speed or ratio on
some data. Its frames are standard Zstandard frames, which libzstd and this library decode back
exactly (the tests decode every one of them with both), but they are not the frames libzstd writes, and
may change from one version of this library to the next. Nothing changes unless a feature is named:

```csharp
var compressor = new ZstdCompressor(level: 3, ZstdExperimentalOptions.EntropyAwareMatches);
```

| feature | what it does | where it helps, and what it costs |
|:--|:--|:--|
| `EntropyAwareMatches` | levels 3 and 4 keep a match only when it costs fewer bits than the literals it replaces, weighed against the entropy of the block's bytes | hexadecimal hashes and identifiers: 16 MiB of random hexadecimal compress at level 3 to 1.985 instead of 1.922 (5 % slower), and at level 4 to 1.986 instead of 1.815 (as fast), level 4's frames decoding twice as fast; on general data it costs ratio and speed (Silesia: 0.3 % less, 7 % slower; text-like data: up to 4 % less) |

The limitations are these:

- `ZstdCompressor`'s sources, and the frames `ZstdDecompressor` decodes, must fit in a span, so they are
  limited to 2 GiB. `ZstdEncoder` and `ZstdDecoder` have no such limit.
- Compression takes the level, the window, the long-distance matcher, the checksum, the header's flags
  and a dictionary. libzstd's finer parameters (the strategy, the hash and chain logs, the target block
  size) are not exposed.
- The processor must be little-endian, and the process 64-bit: the codec reads the format's fields in
  the processor's byte order, and compares pointers that 32-bit addresses would let wrap around. On a
  big-endian processor (IBM Z) or in a 32-bit process (x86, 32-bit Arm, WebAssembly), the constructors
  throw `PlatformNotSupportedException`.

## Performance

| speedup over libzstd 1.6.0, arm64 | ManagedCompressions.Zstd | .NET 11 `System.IO.Compression` |
|:--|--:|--:|
| decompression, silesia.tar | 1.18–1.33× | 0.90–0.91× |
| decompression, small records | 1.35–1.40× | 0.92–0.95× |
| decompression, small records with a dictionary | 1.35–1.51× | 0.78–0.83× |
| compression, silesia.tar | 0.97–1.07× | 0.96–1.01× |
| compression, small records | 1.06–1.53× | 0.87–0.98× |
| compression, small records with a dictionary | 1.07–1.47× | 0.94–1.00× |

The ranges span compression levels 1 to 19. The reference here is libzstd built from source with Apple
clang 21 at `-O3`, which decompresses at the speed of the libzstd 1.6.0 NativeCompressions 1.3.5 ships, and
some 10 % faster than the one .NET 11 ships. On x64, in figures that predate 0.6.0, against the libzstd 1.6.0
NativeCompressions 1.3.4 ships, it runs at 0.9× on silesia.tar, at 0.8–0.9× on small records with a
dictionary and at 1.1× on small records without one, as the repository's
[performance page](https://github.com/Evariops/ManagedCompressions/blob/main/docs/performance.md#zstandard) shows.

The measurements use the data of zstd's own benchmarks, which `bench/zstd-corpus.sh` downloads:

- silesia.tar is the [Silesia corpus](https://sun.aei.polsl.pl//~sdeor/index.php?page=silesia), which
  the benchmarks in zstd's README use, taken as one tar of 211,948,032 bytes compressed into one frame.
- github is the 500 JSON records of GitHub users from zstd's regression tests, 407,963 bytes in all.
  Each record is its own frame, and all frames go through one compressor or decompressor.
- github + dict is the same records with `github.dict`, the 110 KiB dictionary zstd's tests use with
  them.

Three implementations are compared:

- libzstd 1.6.0 compiled at `-O3` with Apple clang 21, the reference
- `ZstandardEncoder` and `ZstandardDecoder` from .NET 11, which wrap the libzstd the runtime ships
- ManagedCompressions.Zstd, compiled with Native AOT

The machine is an Apple M4 Pro (arm64) running macOS 27.3.1, with .NET 11.0.1, on one thread. The three implementations run
in one process and take turns, and each figure is the median of its rounds. MB/s means millions of bytes of
uncompressed data per second. At every level the three write identical frames, which the benchmark
checks, so one compression ratio holds for all of them. Decompression decodes libzstd's frames at each
level. The compression of github was measured again after 0.6.0: the code is faster there by up to 22 %, at
levels 1 to 13. The other figures are 0.6.0's.

### Compression ratio

| level | 1 | 3 | 5 | 7 | 9 | 13 | 16 | 19 |
|:--|--:|--:|--:|--:|--:|--:|--:|--:|
| silesia.tar | 2.896 | 3.205 | 3.378 | 3.518 | 3.588 | 3.674 | 3.834 | 4.011 |
| github | 2.866 | 2.992 | 3.019 | 3.019 | 3.019 | 3.070 | 3.063 | 3.070 |
| github + dict | 9.886 | 9.922 | 10.527 | 10.524 | 10.344 | 10.225 | 10.764 | 10.760 |

### Compression, MB/s

| corpus | implementation | 1 | 3 | 5 | 7 | 9 | 13 | 16 | 19 |
|:--|:--|--:|--:|--:|--:|--:|--:|--:|--:|
| silesia.tar | libzstd 1.6.0 (native) | 771 | 456 | 242 | 153 | 118 | 24.8 | 11.2 | 5.40 |
|  | .NET 11 (System.IO.Compression) | 762 | 450 | 242 | 153 | 117 | 24.6 | 11.1 | 5.17 |
|  | ManagedCompressions.Zstd (Native AOT) | 781 | 467 | 238 | 150 | 114 | 26.4 | 12.0 | 5.79 |
| github | libzstd 1.6.0 (native) | 309 | 295 | 207 | 198 | 152 | 38.8 | 15.3 | 12.5 |
|  | .NET 11 (System.IO.Compression) | 295 | 281 | 199 | 191 | 142 | 38.0 | 13.6 | 10.9 |
|  | ManagedCompressions.Zstd (Native AOT) | 471 | 394 | 232 | 221 | 173 | 49.5 | 16.8 | 13.2 |
| github + dict | libzstd 1.6.0 (native) | 1191 | 1133 | 442 | 234 | 146 | 70.7 | 6.21 | 6.32 |
|  | .NET 11 (System.IO.Compression) | 1151 | 1102 | 442 | 234 | 145 | 70.6 | 5.98 | 5.95 |
|  | ManagedCompressions.Zstd (Native AOT) | 1507 | 1388 | 472 | 265 | 190 | 97.1 | 9.11 | 9.06 |

### Compression, speedup over libzstd 1.6.0 (native)

| corpus | implementation | 1 | 3 | 5 | 7 | 9 | 13 | 16 | 19 |
|:--|:--|--:|--:|--:|--:|--:|--:|--:|--:|
| silesia.tar | .NET 11 (System.IO.Compression) | 0.99× | 0.98× | 1.00× | 1.01× | 1.00× | 0.99× | 0.99× | 0.96× |
|  | ManagedCompressions.Zstd (Native AOT) | 1.01× | 1.02× | 0.98× | 0.98× | 0.97× | 1.07× | 1.07× | 1.07× |
| github | .NET 11 (System.IO.Compression) | 0.96× | 0.95× | 0.96× | 0.96× | 0.94× | 0.98× | 0.89× | 0.87× |
|  | ManagedCompressions.Zstd (Native AOT) | 1.53× | 1.33× | 1.12× | 1.12× | 1.14× | 1.28× | 1.09× | 1.06× |
| github + dict | .NET 11 (System.IO.Compression) | 0.97× | 0.97× | 1.00× | 1.00× | 0.99× | 1.00× | 0.96× | 0.94× |
|  | ManagedCompressions.Zstd (Native AOT) | 1.27× | 1.22× | 1.07× | 1.13× | 1.31× | 1.37× | 1.47× | 1.43× |

### Decompression, MB/s

| corpus | implementation | 1 | 3 | 5 | 7 | 9 | 13 | 16 | 19 |
|:--|:--|--:|--:|--:|--:|--:|--:|--:|--:|
| silesia.tar | libzstd 1.6.0 (native) | 2024 | 1847 | 1842 | 2011 | 2079 | 2172 | 2070 | 1935 |
|  | .NET 11 (System.IO.Compression) | 1833 | 1670 | 1668 | 1817 | 1881 | 1961 | 1883 | 1757 |
|  | ManagedCompressions.Zstd (Native AOT) | 2387 | 2427 | 2456 | 2631 | 2691 | 2764 | 2614 | 2549 |
| github | libzstd 1.6.0 (native) | 772 | 529 | 535 | 538 | 537 | 542 | 544 | 544 |
|  | .NET 11 (System.IO.Compression) | 707 | 500 | 507 | 508 | 507 | 513 | 512 | 512 |
|  | ManagedCompressions.Zstd (Native AOT) | 1080 | 726 | 731 | 735 | 734 | 740 | 735 | 740 |
| github + dict | libzstd 1.6.0 (native) | 3437 | 3523 | 3746 | 3086 | 2956 | 3141 | 3736 | 3726 |
|  | .NET 11 (System.IO.Compression) | 2810 | 2827 | 3002 | 2543 | 2456 | 2590 | 2897 | 2973 |
|  | ManagedCompressions.Zstd (Native AOT) | 4647 | 5012 | 5520 | 4294 | 4125 | 4294 | 5612 | 5612 |

### Decompression, speedup over libzstd 1.6.0 (native)

| corpus | implementation | 1 | 3 | 5 | 7 | 9 | 13 | 16 | 19 |
|:--|:--|--:|--:|--:|--:|--:|--:|--:|--:|
| silesia.tar | .NET 11 (System.IO.Compression) | 0.91× | 0.90× | 0.91× | 0.90× | 0.91× | 0.90× | 0.91× | 0.91× |
|  | ManagedCompressions.Zstd (Native AOT) | 1.18× | 1.31× | 1.33× | 1.31× | 1.29× | 1.27× | 1.26× | 1.32× |
| github | .NET 11 (System.IO.Compression) | 0.92× | 0.95× | 0.95× | 0.94× | 0.94× | 0.95× | 0.94× | 0.94× |
|  | ManagedCompressions.Zstd (Native AOT) | 1.40× | 1.37× | 1.36× | 1.37× | 1.37× | 1.37× | 1.35× | 1.36× |
| github + dict | .NET 11 (System.IO.Compression) | 0.82× | 0.80× | 0.80× | 0.82× | 0.83× | 0.82× | 0.78× | 0.80× |
|  | ManagedCompressions.Zstd (Native AOT) | 1.35× | 1.42× | 1.47× | 1.39× | 1.40× | 1.37× | 1.50× | 1.51× |

To reproduce the measurements (macOS, .NET 11 SDK):

```sh
tools/native-ref/build.sh && bench/zstd-corpus.sh
dotnet publish bench/ManagedCompressions.Zstd.Perf -c Release -f net11.0 -o artifacts/perf
artifacts/perf/ManagedCompressions.Zstd.Perf --corpus silesia,github,github-dict --results corpus.tsv --markdown corpus.md
```

On Windows x64, from Git Bash, the reference is built with a GNU-compatible clang such as
[llvm-mingw](https://github.com/mstorsjo/llvm-mingw), because MSVC builds neither zstd's assembly
Huffman decoder nor its BMI2 dispatch, which libzstd has wherever a GNU-compatible compiler builds it.
`--core N` keeps the timed thread on one logical processor:

```sh
CC=<llvm-mingw>/bin/clang tools/native-ref/build.sh && bench/zstd-corpus.sh
dotnet publish bench/ManagedCompressions.Zstd.Perf -c Release -f net11.0 -o artifacts/perf
artifacts/perf/ManagedCompressions.Zstd.Perf --core 2 --corpus silesia,github,github-dict --results corpus.tsv --markdown corpus.md
```

## Testing

Correctness is checked against libzstd itself:

- Differential tests against libzstd 1.6.0 as NativeCompressions ships it, the same library on every
  .NET the tests run on: ManagedCompressions.Zstd must give back the content libzstd decodes, and write
  libzstd's compressed frames byte for byte, with and without dictionaries. On .NET 11, that library
  is checked to write the same frames as the libzstd of `System.IO.Compression`.
- zstd's golden files, for decompression, decompression errors and dictionaries.
- A decodecorpus corpus: random valid frames from zstd's own generator. They exercise the modes an
  encoder rarely emits, such as RLE and repeated tables, treeless literals and direct Huffman weights.
- Fuzzing, with buffers placed against guard pages.
- Multithreaded compression, checked against libzstd built with threads. These tests are skipped until
  `tools/native-ref/build.sh mt` has built that library.

The golden files and the decodecorpus corpus are binary files that are generated rather than kept in
the repository. `tools/native-ref/testdata.sh` writes them from zstd 1.6.0's sources into
`tests/ManagedCompressions.Zstd.Tests/testdata/`. The tests that read them are skipped without them.

## Building

```sh
tools/native-ref/testdata.sh
dotnet build -c Release
dotnet test
```

The SDK version is pinned in `global.json`. `testdata.sh` downloads the zstd 1.6.0 sources once,
checks their SHA-256, builds zstd's `decodecorpus` with the system C compiler and writes the test
data. It runs on macOS and Linux, and on Windows from Git Bash with a GNU-compatible clang as `CC`. The
native reference that `tools/native-ref/build.sh` builds is only needed for the multithreaded
compression tests and for the benchmarks: dylibs on macOS, DLLs on Windows (with the same `CC`), and
shared objects elsewhere.

## Repository layout

| path | contents |
|---|---|
| `src/ManagedCompressions.Zstd` | the library |
| `tests/ManagedCompressions.Zstd.Tests` | differential tests, golden files, unit tests, fuzzing |
| `bench/ManagedCompressions.Zstd.Perf` | Native AOT benchmarks against libzstd and the platform, in turns (`--corpus`, `--compress`) |
| `bench/ManagedCompressions.Benchmarks` | BenchmarkDotNet benchmarks against NativeCompressions and .NET |
| `bench/zstd-corpus.sh` | downloads the benchmark data into `tests/ManagedCompressions.Zstd.Tests/testdata/corpus` |
| `tools/native-ref` | the native reference, libzstd 1.6.0 built from source with its timing harness (`build.sh`), and the test data's generator (`testdata.sh`) |
| `tests/ManagedCompressions.Zstd.Tests/testdata` | generated, not kept: zstd's golden files and the decodecorpus corpus (`testdata.sh`), and the benchmark data (`zstd-corpus.sh`) |

## License

ManagedCompressions.Zstd is licensed under the
[MIT License](https://github.com/Evariops/ManagedCompressions/blob/main/LICENSE). Its compressor is
derived from libzstd 1.6.0, and that part remains under zstd's BSD license, as does the test data
copied from the zstd repository. See [NOTICE](https://github.com/Evariops/ManagedCompressions/blob/main/NOTICE),
which the package carries.
