# Performance

The README gives one line per codec. This page has the full results behind those lines, what they
measure, and how to run the benchmarks yourself.

## How to read the tables

Every codec is measured against the native library it reimplements, on the same machine, on one thread.
Most tables give a ratio: the managed speed divided by the native speed. Above 1.00× the managed code is
faster, and **bold** marks a lead of 10 % or more.

**The arm64 figures are those of the code after 0.6.0, faster there than 0.6.0; the x64 ones predate 0.6.0.** On x64, 0.6.0's compressors and decoders are faster
than the ones measured here in most cases, and have yet to be measured again. Do not read one machine's
ratios against the other's until they are.

The compressors write the same bytes as the native libraries, so both sides do the same work and
produce the same output. The tables compare speed only; the [compression ratios](#compression-ratios)
are shared.

### What runs on the native side

| Codec | Native library | Called through |
|:--|:--|:--|
| Zstandard, x64 | libzstd 1.6.0 | NativeCompressions.Zstandard 1.3.4, its context reused |
| Zstandard, arm64 | libzstd 1.6.0 | NativeCompressions.Zstandard 1.3.5, its context reused |
| LZ4, x64 | lz4 1.11.1 | NativeCompressions.LZ4 1.3.4, its high-compression state kept from block to block |
| LZ4, arm64 | lz4 1.11.1 | NativeCompressions.LZ4 1.3.5, its high-compression state kept from block to block |
| Brotli | brotli 1.1.1, the one .NET ships | `BrotliEncoder.TryCompress`, `BrotliDecoder.TryDecompress` |
| XZ | liblzma 5.8.5, built from xz-utils' sources with GCC 16.2 on x64, Apple clang 21 on arm64 | `lzma_easy_buffer_encode` (CRC64), `lzma_stream_buffer_decode` |
| zlib | zlib-ng, the one .NET ships | `deflate` and `inflate`, set up and ended at each call, as .NET 11's `TryCompress` and `TryDecompress` do |

[NativeCompressions](https://github.com/Cysharp/NativeCompressions) is Cysharp's binding of the native
libraries. The managed compressors write libzstd 1.6.0's bytes, and lz4 1.12.0's, a version later than
NativeCompressions': at LZ4's levels 9 and 10 the two write different blocks, 0.01 % apart in size.

### The machines

| | arm64 | x64 |
|:--|:--|:--|
| Processor | Apple M4 Pro | AMD Ryzen 9 7950X (Zen 4, AVX-512) |
| System | macOS 27.3.1 | Linux 7.3 (Bluefin) |
| .NET | 11.0.1 | 11.0.1 |

The native side is stronger on x64. libzstd has a hand-written assembly Huffman decoder and BMI2 code
paths, and liblzma an LZMA decoder in assembly, all for x86-64 only. On arm64 there is no counterpart, so
the managed decoders of Zstandard and XZ lead there and trail on x64.

**The build of the native library matters as much as its version.** The x64 machine ran Windows 11 for
the figures this page gave before. There, liblzma was built with MSVC, which leaves its assembly decoder
out, and XZ decompression came out at 0.90 to 0.93×. Against the GCC build measured here, the kind Linux
distributions generally ship, it is 0.66 to 0.67×: the managed code runs at the same speed, the native one faster.
The Windows results remain in [`bench/results/x64`](../bench/results/x64).

### The workloads

- **silesia.tar** (211 MB) as one frame, block or stream.
- **64 KiB pages**: the same file cut into 64 KiB pieces, each compressed on its own, as a columnar file
  format or a network protocol would.
- **JSON records**: 500 records of about 800 bytes each, zstd's own regression data, each compressed on
  its own.
- **JSON records with a dictionary**: the same records with their 110 KiB dictionary (Zstandard only).

## Zstandard

Decompression is 1.2 to 1.3× as fast on arm64 on large inputs, and 1.4 to 1.5× on small records. On x64,
where libzstd has its assembly, it runs at 0.9× on large inputs, at 0.8 to 0.9× on small records with a dictionary, and 1.1× as fast on small
records without one. Compression runs libzstd's algorithms step for step to write its exact bytes, so on
large inputs it does the same work and runs at about the same speed, from 3 % slower to 12 % faster. Small
records compress faster, 1.3 to 1.6× as fast on arm64, because the managed code has a smaller fixed cost per
frame and builds its Huffman tables without going through the symbols that do not occur.

On arm64, NativeCompressions' libzstd decompresses at the speed of a libzstd 1.6.0 built from source with
Apple clang 21, and the one .NET 11 ships about 10 % slower
([details](../src/ManagedCompressions.Zstd/README.md#performance)).

| Decompression | | 1 | 3 | 5 | 7 | 9 | 13 | 16 | 19 |
|:--|:--|--:|--:|--:|--:|--:|--:|--:|--:|
| silesia.tar, one frame | arm64 | **1.17×** | **1.31×** | **1.34×** | **1.30×** | **1.29×** | **1.27×** | **1.26×** | **1.31×** |
|  | x64 | 0.89× | 0.91× | 0.91× | 0.91× | 0.90× | 0.89× | 0.90× | 0.90× |
| silesia.tar, 64 KiB pages | arm64 | **1.20×** | **1.27×** | **1.33×** | **1.30×** | **1.29×** | **1.28×** | **1.32×** | **1.34×** |
|  | x64 | 0.89× | 0.90× | 0.91× | 0.90× | 0.91× | 0.90× | 0.91× | 0.91× |
| JSON records | arm64 | **1.43×** | **1.45×** | **1.46×** | **1.47×** | **1.47×** | **1.45×** | **1.44×** | **1.44×** |
|  | x64 | **1.11×** | 1.09× | 1.09× | 1.09× | 1.08× | **1.10×** | 1.09× | **1.11×** |
| JSON records + dictionary | arm64 | **1.46×** | **1.46×** | **1.47×** | **1.45×** | **1.44×** | **1.42×** | **1.51×** | **1.51×** |
|  | x64 | 0.81× | 0.85× | 0.87× | 0.88× | 0.90× | 0.88× | 0.79× | 0.81× |

| Compression | | 1 | 3 | 5 | 7 | 9 | 13 | 16 | 19 |
|:--|:--|--:|--:|--:|--:|--:|--:|--:|--:|
| silesia.tar, one frame | arm64 | 1.01× | 1.03× | 0.97× | 0.97× | 0.97× | 1.01× | 1.07× | 1.05× |
|  | x64 | 1.01× | 1.01× | 0.99× | 1.00× | 1.02× | 1.04× | 0.98× | 1.05× |
| silesia.tar, 64 KiB pages | arm64 | 1.03× | 1.01× | 0.97× | 0.98× | 1.01× | 1.06× | **1.12×** | **1.12×** |
|  | x64 | 1.03× | 1.00× | 0.98× | 1.00× | 1.06× | 0.99× | 1.09× | 1.08× |
| JSON records | arm64 | **1.59×** | **1.39×** | **1.32×** | **1.30×** | **1.26×** | **1.45×** | **1.47×** | **1.50×** |
|  | x64 | **1.28×** | **1.15×** | 1.04× | 1.03× | **1.22×** | 1.03× | **1.10×** | **1.11×** |
| JSON records + dictionary | arm64 | **1.31×** | **1.31×** | 1.05× | **1.14×** | **1.38×** | **1.46×** | **1.63×** | **1.59×** |
|  | x64 | **1.31×** | **1.27×** | 1.00× | 0.99× | 1.03× | **1.14×** | 1.09× | 1.09× |

### In MB/s, under the JIT and Native AOT

silesia.tar in one call, measured with BenchmarkDotNet. Throughput is in MB/s of uncompressed data. x64's
table is against libzstd 1.5.7 and was measured under Windows 11, so read its ratios for the difference
between the JIT and Native AOT, not beside those above.

| arm64 | Level | Native | JIT | JIT × | AOT | AOT × |
|:--|--:|--:|--:|--:|--:|--:|
| **Decompression** | 1 | 2,020 | 2,373 | **1.18×** | 2,393 | **1.19×** |
|  | 3 | 1,852 | 2,433 | **1.31×** | 2,429 | **1.32×** |
|  | 9 | 2,081 | 2,705 | **1.30×** | 2,701 | **1.30×** |
|  | 19 | 1,941 | 2,544 | **1.31×** | 2,536 | **1.30×** |
| **Compression** | 1 | 769 | 774 | 1.01× | 783 | 1.02× |
|  | 3 | 455 | 466 | 1.02× | 470 | 1.03× |
|  | 9 | 118 | 114 | 0.96× | 115 | 0.97× |
|  | 19 | 5.3 | 5.9 | **1.11×** | 5.8 | 1.09× |

| x64 | Level | Native | JIT | JIT × | AOT | AOT × |
|:--|--:|--:|--:|--:|--:|--:|
| **Decompression** | 1 | 2,105 | 2,149 | 1.02× | 2,171 | 1.03× |
|  | 3 | 1,835 | 1,982 | 1.08× | 2,022 | **1.10×** |
|  | 9 | 1,989 | 2,176 | 1.09× | 2,200 | **1.11×** |
|  | 19 | 1,830 | 1,988 | 1.09× | 2,032 | **1.10×** |
| **Compression** | 1 | 690 | 709 | 1.03× | 696 | 1.01× |
|  | 3 | 435 | 425 | 0.98× | 421 | 0.97× |
|  | 9 | 112 | 109 | 0.97× | 112 | 1.03× |
|  | 19 | 5.4 | 5.7 | 1.06× | 5.7 | 1.08× |

### Against .NET 11's own Zstandard

.NET 11's `ZstandardEncoder` and `ZstandardDecoder` wrap the libzstd the runtime ships. On arm64 it
decompresses at 0.90 to 0.91× of NativeCompressions' speed and compresses at 0.99 to 1.00×, 0.95 to 0.98× at
level 19. On x64, under Windows 11, it runs at 0.82 to 1.03×.

Zstandard level 19 and LZ4 level 12 take 11 to 45 seconds a call, so they are measured on three calls
instead of ten. From the JIT's job to Native AOT's, the native code being the same, NativeCompressions took
40.0 s, then 39.9 s at level 19 on arm64, and .NET 42.1 s, then 40.8 s; on x64, 39.2 s, then 39.7 s, and
40.2 s, then 38.6 s.

## LZ4

On arm64, large inputs decompress 1.13 to 1.16× as fast as with NativeCompressions' lz4 and compress 1.00 to
1.27× as fast. **Part of that lead is that library's**: against an lz4 1.12.0 built from source, large inputs
decompress 1.04 to 1.07× as fast and compress 1.00 to 1.24× as fast ([below](#lz4-arm64-source)). Levels 3 to
9 are slower than lz4 on the JSON records: 0.95× of 1.11.1, 0.82× of 1.12.0. On x64,
decompression runs up to 5 % slower than lz4, and the compression of large inputs at 0.92 to 0.99× of it.

| Decompression | | 1 | 2 | 3 | 6 | 9 | 12 |
|:--|:--|--:|--:|--:|--:|--:|--:|
| silesia.tar, one block | arm64 | **1.14×** | **1.16×** | **1.16×** | **1.15×** | **1.16×** | **1.15×** |
|  | x64 | 0.97× | 0.98× | 0.96× | 0.96× | 0.96× | 0.95× |
| silesia.tar, 64 KiB pages | arm64 | **1.14×** | **1.13×** | **1.14×** | **1.13×** | **1.13×** | **1.13×** |
|  | x64 | 0.97× | 0.97× | 0.95× | 0.95× | 0.96× | 1.00× |
| JSON records | arm64 | **1.39×** | **1.44×** | **1.50×** | **1.46×** | **1.47×** | **1.48×** |
|  | x64 | 1.01× | 0.99× | 0.99× | 0.99× | 0.99× | 0.99× |

| Compression | | 1 | 2 | 3 | 6 | 9 | 12 |
|:--|:--|--:|--:|--:|--:|--:|--:|
| silesia.tar, one block | arm64 | 1.06× | **1.27×** | **1.13×** | **1.11×** | **1.11×** | 1.06× |
|  | x64 | 0.92× | 0.95× | 0.99× | 0.99× | 0.96× | 0.94× |
| silesia.tar, 64 KiB pages | arm64 | 1.00× | **1.12×** | **1.10×** | 1.09× | **1.12×** | 1.08× |
|  | x64 | 0.97× | 0.94× | 0.97× | 0.97× | 0.97× | 0.92× |
| JSON records | arm64 | **1.35×** | 1.03× | 0.95× | 0.95× | 0.96× | **1.30×** |
|  | x64 | **1.14×** | 0.96× | 0.96× | 0.96× | 0.82× | 0.78× |

**Levels 2 to 12 run lz4 on a state kept from block to block** (`LZ4_resetStreamHC_fast`, then
`LZ4_compress_HC_continue`), as the managed compressor keeps its tables. `LZ4_compress_HC_extStateHC`
clears 256 KiB of tables before every block instead: this page's earlier arm64 figures, taken through it,
gave 3 to 6× on the JSON records, most of it that clearing.

<a id="lz4-arm64-source"></a>
**On arm64, the native library decides much of the ratio.** The same measures against lz4 1.12.0 built by
`tools/native-ref/build-lz4.sh` with Apple clang 21, one process:

| arm64, against lz4 1.12.0 from source | | 1 | 2 | 3 | 6 | 9 | 12 |
|:--|:--|--:|--:|--:|--:|--:|--:|
| Decompression | silesia.tar, one block | 1.06× | 1.07× | 1.07× | 1.06× | 1.06× | 1.06× |
|  | silesia.tar, 64 KiB pages | 1.04× | 1.05× | 1.04× | 1.04× | 1.05× | 1.04× |
|  | JSON records | 1.06× | 1.03× | 1.03× | 1.03× | 1.04× | 1.03× |
| Compression | silesia.tar, one block | 1.07× | **1.24×** | 1.04× | 1.08× | 1.04× | 1.00× |
|  | silesia.tar, 64 KiB pages | 1.02× | 1.08× | 1.02× | 1.05× | 1.05× | 1.01× |
|  | JSON records | **1.35×** | 1.03× | 0.82× | 0.83× | 0.83× | 1.09× |

The managed code runs at the same speed in both. On the JSON records it is the native decoder that goes from
some 7,500 MB/s in NativeCompressions' build to 9,200 for the same lz4 1.11.1 built from source, and to
10,600 for 1.12.0. NativeCompressions' ratios on small records, 1.39 to 1.50×, say more of its build than of
the managed decoder.

**Why level 1 wins on small records.** lz4's fast levels clear a 16 KiB table before every block. For
blocks under 1 KiB, the managed compressor keeps that table instead, and numbers each block's positions
past the previous block's, so that stale entries read exactly as cleared ones. The output is unchanged,
and small blocks skip the clearing. From 1 KiB on it clears the table too: a freshly cleared table, all
in cache, saves more than the clearing costs.

**Some x64 results move from one process to the next.** Levels 9 and 12 on the JSON records ran at 0.70 to
0.85× over six processes, because the JIT compiles the hash chains differently, and level 9 on silesia.tar at
0.88 to 1.05× over six. Those rows are medians.

### In MB/s, under the JIT and Native AOT

| arm64 | Level | Native | JIT | JIT × | AOT | AOT × |
|:--|--:|--:|--:|--:|--:|--:|
| **Decompression** | 1 | 5,805 | 6,657 | **1.15×** | 6,576 | **1.14×** |
|  | 9 | 5,439 | 6,278 | **1.15×** | 6,245 | **1.15×** |
|  | 12 | 5,606 | 6,444 | **1.15×** | 6,388 | **1.14×** |
| **Compression** | 1 | 990 | 1,032 | 1.04× | 1,042 | 1.05× |
|  | 9 | 53 | 58 | **1.11×** | 59 | **1.12×** |
|  | 12 | 19.3 | 20.1 | 1.04× | 19.7 | 1.02× |

| x64 | Level | Native | JIT | JIT × | AOT | AOT × |
|:--|--:|--:|--:|--:|--:|--:|
| **Decompression** | 1 | 6,265 | 6,407 | 1.02× | 6,276 | 1.00× |
|  | 9 | 5,989 | 6,059 | 1.01× | 5,924 | 1.00× |
|  | 12 | 6,161 | 6,168 | 1.00× | 6,097 | 0.99× |
| **Compression** | 1 | 997 | 954 | 0.96× | 961 | 0.96× |
|  | 9 | 56 | 53 | 0.95× | 51 | 0.91× |
|  | 12 | 18.4 | 16.8 | 0.91× | 16.4 | 0.89× |

## Brotli

On arm64, the managed decoder is 1.14 to 1.37× as fast as .NET's brotli on silesia.tar and 1.07 to 1.22× on
the JSON records, twice as fast on the streams of quality 2. The compressor is 1.2 to 1.9× as fast on the
records. On silesia.tar and its sample it is as fast or faster at every quality but 0, at 0.98×, and twice as
fast at quality 11.

On x64, the decoder is up to 1.25× as fast as .NET's brotli on silesia.tar, and the compressor runs at 0.9 to
1.2× of it. On the JSON records the decoder runs at 0.9×, and the compressor at 0.8 to 1.1×, but for
quality 9, where brotli spends its time preparing tables for each record.

**The x64 ratios depend on the allocator.** brotli allocates its tables at every call. glibc hands it back
memory it already has; made to return that memory to the system at each release, brotli falls from 52 to
3 MB/s at quality 5 on the JSON records, and the managed compressor is 13× as fast. Under Windows 11, on the same machine, brotli compressed the JSON records
at 5 MB/s at quality 5, against some 60 under Linux: the managed compressor came out 12 to 21× as fast at
qualities 5 to 9, and at least as fast as brotli at every quality
([results](../bench/results/x64/brotli-compression.md)).

What makes it fast is not redoing work. The compressor keeps its tables from one stream to the
next, where brotli allocates and clears them at every call. It also prefetches its hash table lines
ahead of the search, writes its bits through a 64-bit accumulator, and runs the block splitter of
qualities 10 and 11 on vectors. The decoder writes straight into the destination instead of a ring
buffer, decodes literals in runs between its checks, and uses 10-bit lookup tables where brotli's have 8
([details](../src/ManagedCompressions.Brotli/README.md#how-it-is-fast)).

| Compression | | 0 | 1 | 4 | 5 | 9 | 10 | 11 |
|:--|:--|--:|--:|--:|--:|--:|--:|--:|
| silesia.tar sample, one stream | arm64 | 0.98× | **1.30×** | 1.05× | **1.17×** | **1.58×** | **1.59×** | **2.07×** |
|  | x64 | 0.97× | 1.04× | 0.94× | **1.14×** | **1.12×** | **1.10×** | 1.08× |
| JSON records | arm64 | **1.20×** | **1.22×** | **1.55×** | **1.38×** | **1.35×** | **1.46×** | **1.91×** |
|  | x64 | 1.08× | 1.03× | 0.85× | 0.83× | **37.9×** | 0.98× | 1.01× |

| Decompression | | 1 | 4 | 5 | 9 | 11 |
|:--|:--|--:|--:|--:|--:|--:|
| silesia.tar, one stream | arm64 | **1.34×** | **1.37×** | **1.24×** | **1.26×** | **1.14×** |
|  | x64 | **1.24×** | **1.21×** | **1.11×** | **1.14×** | 1.01× |
| silesia.tar, 64 KiB pages | arm64 | **1.33×** | **1.27×** | **1.24×** | **1.24×** | **1.21×** |
|  | x64 | **1.19×** | **1.12×** | **1.14×** | 1.09× | 1.02× |
| JSON records | arm64 | **1.22×** | **1.12×** | 1.09× | 1.09× | **1.10×** |
|  | x64 | 0.94× | 0.94× | 0.92× | 0.91× | 0.95× |

Each x64 figure is the median of up to ten processes, and the compression ones move from process to process:
at quality 4 the sample came out between 0.9 and 1.9×, because brotli's own speed changes. On arm64, the
records are the median of three processes. The raw results, for [arm64](../bench/results/arm64/levels.md) and
[x64](../bench/results/x64/linux/levels.md), have the ranges and every quality.

### In MB/s, under the JIT and Native AOT

silesia.tar in one call, measured with BenchmarkDotNet, a quality a process.

| arm64 | Quality | Native | JIT | JIT × | AOT | AOT × |
|:--|--:|--:|--:|--:|--:|--:|
| **Decompression** | 1 | 545 | 725 | **1.33×** | 730 | **1.34×** |
|  | 4 | 693 | 938 | **1.35×** | 945 | **1.36×** |
|  | 9 | 735 | 924 | **1.26×** | 956 | **1.39×** |
| **Compression** | 1 | 373 | 474 | **1.27×** | 475 | **1.25×** |
|  | 4 | 182 | 186 | 1.02× | 190 | 1.04× |
|  | 9 | 21.3 | 27.8 | **1.31×** | 28.2 | **1.33×** |

## XZ

liblzma's buffer calls build and free their coder at every call, where the managed compressor and
decompressor keep theirs. That fixed cost is what the compression of small inputs shows. On a large
stream, compression runs at liblzma's speed or faster on both machines. Decompression is 1.14 to 1.18× as
fast on arm64, on every workload, and runs at two thirds of liblzma's speed on x64: liblzma's decoder is
written in x86-64 assembly, without branches. Built without that assembly, by the
same compiler, liblzma leads the managed decoder by 7 % on that file, not by 50 %. The managed decoder
leads there on the JSON records at preset 9 alone, where liblzma allocates a 64 MiB dictionary for each. The
ratios of small inputs, too, depend on the system: under Windows 11, the records compressed 18.6× as fast at
preset 1.

| Compression | | 0 | 1 | 3 | 6 | 9 |
|:--|:--|--:|--:|--:|--:|--:|
| silesia.tar, one stream | arm64 | **1.21×** | **1.25×** | **1.41×** | **1.13×** | **1.18×** |
|  | x64 | **1.42×** | **1.25×** | 1.08× | 1.01× | 1.01× |
| silesia.tar, 64 KiB pages | arm64 | **1.28×** | **1.23×** | **1.16×** | 0.96× | 0.96× |
|  | x64 | **1.44×** | **1.19×** | **1.21×** | 1.03× | **1.35×** |
| JSON records | arm64 | **1.87×** | **2.64×** | **4.97×** | **2.79×** | **8.58×** |
|  | x64 | **1.68×** | **2.38×** | **5.78×** | **3.85×** | **22.4×** |

| Decompression | | 0 | 1 | 3 | 6 | 9 |
|:--|:--|--:|--:|--:|--:|--:|
| silesia.tar, one stream | arm64 | **1.14×** | **1.17×** | **1.18×** | **1.17×** | **1.18×** |
|  | x64 | 0.67× | 0.66× | 0.66× | 0.66× | 0.67× |
| silesia.tar, 64 KiB pages | arm64 | **1.15×** | **1.15×** | **1.16×** | **1.14×** | **1.14×** |
|  | x64 | 0.67× | 0.67× | 0.67× | 0.66× | 0.71× |
| JSON records | arm64 | **1.14×** | **1.14×** | **1.15×** | **1.14×** | **1.15×** |
|  | x64 | 0.78× | 0.77× | 0.78× | 0.79× | **1.59×** |

## zlib

The zlib package writes streams of its own rather than zlib's bytes, so its compression
ratios differ too: from level 2 on they are within 0.7 % of zlib-ng's, and level 1 is about a sixth
smaller, because it searches where zlib-ng's level 1 only writes fixed codes.

| Workload | | Decompression | Compression |
|:--|:--|--:|--:|
| silesia.tar, one stream | arm64 | 1.49 to 1.55× | 1.74× at level 1, 1.04 to 1.38× from level 2 |
|  | x64 | 1.09 to 1.19× | 1.41× at level 1, 0.87 to 0.93× from level 2 |
| silesia.tar, 64 KiB pages | arm64 | 1.48 to 1.53× | 1.61× at level 1, 1.09 to 1.27× from level 2 |
|  | x64 | 1.16 to 1.17× | 1.36× at level 1, 0.85 to 0.91× from level 2 |
| JSON records | arm64 | 1.66 to 1.80× | 1.89× at level 1, 1.88 to 2.34× from level 2 |
|  | x64 | 1.35 to 1.44× | 1.36× at level 1, 1.46 to 1.79× from level 2 |

On x64, level 1 was measured again after 0.6.0, unlike the rest of that machine's figures. Its compressor has
changed since it was measured on arm64.

More tables, with the streaming decoder and records of several sizes, are in
[the zlib package's README](../src/ManagedCompressions.Zlib/README.md#speed).

## Compression ratios

The managed compressors write the native bytes, so these ratios hold for both sides, on every machine.

| Zstandard level | 1 | 3 | 5 | 7 | 9 | 13 | 16 | 19 |
|:--|--:|--:|--:|--:|--:|--:|--:|--:|
| silesia.tar | 2.90 | 3.20 | 3.38 | 3.52 | 3.59 | 3.67 | 3.83 | 4.01 |
| JSON records + dictionary | 9.89 | 9.92 | 10.53 | 10.52 | 10.34 | 10.22 | 10.76 | 10.76 |

| LZ4 level | 1 | 2 | 3 | 6 | 9 | 12 |
|:--|--:|--:|--:|--:|--:|--:|
| silesia.tar | 2.10 | 2.38 | 2.61 | 2.70 | 2.72 | 2.74 |

| Brotli quality | 0 | 1 | 2 | 4 | 5 | 9 | 10 | 11 |
|:--|--:|--:|--:|--:|--:|--:|--:|--:|
| silesia.tar, 1 MiB every 16 MiB | 2.25 | 2.44 | 2.60 | 2.66 | 2.88 | 2.95 | 3.21 | 3.31 |
| JSON records | 2.43 | 2.78 | 2.86 | 3.05 | 3.31 | 3.33 | 3.33 | 3.47 |

| XZ preset | 0 | 1 | 3 | 6 | 9 |
|:--|--:|--:|--:|--:|--:|
| silesia.tar | 3.39 | 3.63 | 3.80 | 4.31 | 4.35 |
| JSON records | 2.38 | 2.39 | 2.39 | 2.41 | 2.41 |

## .NET 10

The figures are .NET 11's. .NET 10 runs the managed codecs at nearly the same speed: on the x64 machine under
Windows 11, for Zstandard and LZ4, at levels 1, 3 and 9 of every level-by-level workload, its ratio against
the native side is 0.99 of .NET 11's on average. Two cases are 7 % slower, which is as much as they vary
between two processes on the same runtime ([results](../bench/results/x64/dotnet10/README.md)). On the arm64
machine the same levels give 0.99 on average too, and one case 7 % slower, Zstandard's decompression of the
JSON records with their dictionary at level 1 ([results](../bench/results/arm64/dotnet10/README.md)).

## How it was measured

There are two benchmarks.

**The level-by-level tables** come from `bench/ManagedCompressions.Bench`. It times the native and the
managed side in alternating rounds and reports each side's median, and the speedup taken round by round. A warm-up first lets the JIT reach its final, profiled code. The first round also
checks that the managed output matches the native output byte for byte, and that everything decodes
back.

**The MB/s tables** come from `bench/ManagedCompressions.Benchmarks`, which runs BenchmarkDotNet the way
NativeCompressions' own README does, under the JIT and under Native AOT. Each case first runs the managed
codec on the first MiB of silesia.tar, so that the JIT has produced its final code, as it would have in a
running service; a single 211 MB call would otherwise be measured in an earlier tier. Native AOT compiles
for the machine's instruction set: `native` on arm64, `x86-64-v4` on x64. On x64, ILC from 11.0.0-rc.1 to
11.0.0 compiles a branch on `AvxVnni.IsSupported` into an infinite loop with `native`, which hangs
BenchmarkDotNet's CPU detection ([dotnet/runtime#135603](https://github.com/dotnet/runtime/issues/135603)).

On Windows the benchmarks run at high priority, and `--core 2` keeps the level-by-level benchmark's
timed thread on one logical processor. On macOS that thread runs on a performance core at full clock.
On Linux the harness does neither: `taskset -c 10-13` keeps the process on four cores, those of the x64
machine's second half here, and the machine has to be quiet.

## Running the benchmarks

Fetch the data first. The native side comes from NuGet and from .NET, except for two libraries built
from source:

```sh
bench/zstd-corpus.sh                 # silesia.zip and zstd's JSON records, downloaded and checked
tools/native-ref/build-xz.sh         # liblzma 5.8.5, the native side of XZ
tools/native-ref/build.sh mt         # libzstd with threads, for parallel compression
```

Then run either benchmark:

```sh
dotnet run -c Release -f net11.0 --project bench/ManagedCompressions.Bench -- --codecs zstd,lz4,brotli,xz,zlib --seconds 3
dotnet run -c Release --project bench/ManagedCompressions.Benchmarks -- --filter '*'
```

Use `-f net10.0` to measure on .NET 10, and add `--core 2` on Windows. Run them on a quiet machine: CI never runs them, because their
figures mean nothing on a shared runner.

The raw results, with every level and the exact environment of each run:

| | arm64 | x64 |
|:--|:--|:--|
| Level by level | [`levels.md`](../bench/results/arm64/levels.md) | [`linux/levels.md`](../bench/results/x64/linux/levels.md) |
| Level by level, Windows 11, older native libraries | | [`levels.md`](../bench/results/x64/levels.md), [`xz-levels.md`](../bench/results/x64/xz-levels.md), [`zlib-levels.md`](../bench/results/x64/zlib-levels.md), [`brotli-compression.md`](../bench/results/x64/brotli-compression.md) |
| BenchmarkDotNet, x64 under Windows 11 | [`benchmarkdotnet-silesia.md`](../bench/results/arm64/benchmarkdotnet-silesia.md) | [`benchmarkdotnet-silesia.md`](../bench/results/x64/benchmarkdotnet-silesia.md) |
| .NET 10, x64 under Windows 11 | [`dotnet10/`](../bench/results/arm64/dotnet10/README.md) | [`dotnet10/`](../bench/results/x64/dotnet10/README.md) |
