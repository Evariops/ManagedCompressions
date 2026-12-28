# Performance

The README gives one line per codec. This page has the full results behind those lines, what they
measure, and how to run the benchmarks yourself.

## How to read the tables

Every codec is measured against the native library it reimplements, on the same machine, on one thread.
Most tables give a ratio: the managed speed divided by the native speed. Above 1.00× the managed code is
faster, and **bold** marks a lead of 10 % or more.

**The figures of this page predate 0.6.0.** Its compressors and decoders are faster than the ones measured
here in most cases, and have yet to be measured again.
[Very repetitive content](#very-repetitive-content) is the exception.

The compressors write the same bytes as the native libraries, so both sides do the same work and
produce the same output. The tables compare speed only; the [compression ratios](#compression-ratios)
are shared.

### What runs on the native side

| Codec | Native library | Called through |
|:--|:--|:--|
| Zstandard, x64 | libzstd 1.6.0 | NativeCompressions.Zstandard 1.3.4, its context reused |
| Zstandard, arm64 | libzstd 1.5.7, built at `-O3` | NativeCompressions 1.1.0, its context reused |
| LZ4, x64 | lz4 1.11.1 | NativeCompressions.LZ4 1.3.4, its high-compression state kept from block to block |
| LZ4, arm64 | lz4 1.10.0 | NativeCompressions 1.1.0, `LZ4_compress_HC_extStateHC` (see [LZ4](#lz4)) |
| Brotli | brotli 1.1.1, the one .NET ships | `BrotliEncoder.TryCompress`, `BrotliDecoder.TryDecompress` |
| XZ | liblzma 5.8.5, built from xz-utils' sources with GCC 16.2 | `lzma_easy_buffer_encode` (CRC64), `lzma_stream_buffer_decode` |
| zlib | zlib-ng, the one .NET ships | `deflate` and `inflate`, set up and ended at each call, as .NET 11's `TryCompress` and `TryDecompress` do |

[NativeCompressions](https://github.com/Cysharp/NativeCompressions) is Cysharp's binding of the native
libraries. The managed compressors write libzstd 1.6.0's bytes. The arm64 figures are against 1.5.7, the
version NativeCompressions shipped when they were measured, and 1.6.0 decompresses faster: 3 to 11 %
faster on silesia.tar on the x64 machine, both built with GCC 16.2. Expect the arm64 leads to shrink
when they are measured again.

### The machines

| | arm64 | x64 |
|:--|:--|:--|
| Processor | Apple M4 Pro | AMD Ryzen 9 7950X (Zen 4, AVX-512) |
| System | macOS 26.7 | Linux 7.3 (Bluefin) |
| .NET | 11.0.0-rc.1 | 11.0.1 |

The native side is stronger on x64. libzstd has a hand-written assembly Huffman decoder and BMI2 code
paths, and liblzma an LZMA decoder in assembly, all for x86-64 only. On arm64 there is no counterpart, so
the managed decoder of Zstandard leads there and trails on x64.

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

Decompression is 1.3 to 1.5× as fast on arm64, on every workload. On x64, where libzstd has its assembly, it
runs at 0.9× on large inputs, at 0.8 to 0.9× on small records with a dictionary, and 1.1× as fast on small
records without one. Compression runs libzstd's algorithms step for step to write its exact bytes, so on
large inputs it does the same work and runs at the same speed, from 5 % slower to 9 % faster. Small records
compress faster because the managed code has a smaller fixed cost per frame.

On arm64, NativeCompressions' libzstd decompresses at the speed of the one .NET ships. A libzstd built
from source with Apple clang 21 is about 20 % faster; against that one, the managed decoder is 1.11 to
1.21× as fast ([details](../src/ManagedCompressions.Zstd/README.md#performance)).

| Decompression | | 1 | 3 | 5 | 7 | 9 | 13 | 16 | 19 |
|:--|:--|--:|--:|--:|--:|--:|--:|--:|--:|
| silesia.tar, one frame | arm64 | **1.29×** | **1.47×** | **1.48×** | **1.46×** | **1.44×** | **1.43×** | **1.39×** | **1.47×** |
|  | x64 | 0.89× | 0.91× | 0.91× | 0.91× | 0.90× | 0.89× | 0.90× | 0.90× |
| silesia.tar, 64 KiB pages | arm64 | **1.26×** | **1.36×** | **1.46×** | **1.42×** | **1.42×** | **1.40×** | **1.47×** | **1.48×** |
|  | x64 | 0.89× | 0.90× | 0.91× | 0.90× | 0.91× | 0.90× | 0.91× | 0.91× |
| JSON records | arm64 | **1.49×** | **1.50×** | **1.51×** | **1.50×** | **1.51×** | **1.50×** | **1.48×** | **1.50×** |
|  | x64 | **1.11×** | 1.09× | 1.09× | 1.09× | 1.08× | **1.10×** | 1.09× | **1.11×** |
| JSON records + dictionary | arm64 | **1.44×** | **1.46×** | **1.49×** | **1.42×** | **1.42×** | **1.41×** | **1.53×** | **1.52×** |
|  | x64 | 0.81× | 0.85× | 0.87× | 0.88× | 0.90× | 0.88× | 0.79× | 0.81× |

| Compression | | 1 | 3 | 5 | 7 | 9 | 13 | 16 | 19 |
|:--|:--|--:|--:|--:|--:|--:|--:|--:|--:|
| silesia.tar, one frame | arm64 | 1.00× | 1.01× | 0.96× | 0.96× | 0.98× | 0.97× | 1.01× | 1.08× |
|  | x64 | 1.01× | 1.01× | 0.99× | 1.00× | 1.02× | 1.04× | 0.98× | 1.05× |
| silesia.tar, 64 KiB pages | arm64 | 1.01× | 1.01× | 0.96× | 0.96× | 0.95× | 1.04× | 1.00× | 0.98× |
|  | x64 | 1.03× | 1.00× | 0.98× | 1.00× | 1.06× | 0.99× | 1.09× | 1.08× |
| JSON records | arm64 | **1.29×** | **1.19×** | **1.12×** | 1.09× | **1.17×** | **1.24×** | **1.16×** | **1.14×** |
|  | x64 | **1.28×** | **1.15×** | 1.04× | 1.03× | **1.22×** | 1.03× | **1.10×** | **1.11×** |
| JSON records + dictionary | arm64 | **1.31×** | **1.35×** | 0.97× | 0.93× | 0.93× | **1.39×** | **1.33×** | **1.31×** |
|  | x64 | **1.31×** | **1.27×** | 1.00× | 0.99× | 1.03× | **1.14×** | 1.09× | 1.09× |

### In MB/s, under the JIT and Native AOT

silesia.tar in one call, measured with BenchmarkDotNet. Throughput is in MB/s of uncompressed data. Both
tables are against libzstd 1.5.7, and x64's was measured under Windows 11, so read its ratios for the
difference between the JIT and Native AOT, not beside those above.

| arm64 | Level | Native | JIT | JIT × | AOT | AOT × |
|:--|--:|--:|--:|--:|--:|--:|
| **Decompression** | 1 | 1,825 | 2,378 | **1.30×** | 2,391 | **1.30×** |
|  | 3 | 1,663 | 2,413 | **1.45×** | 2,434 | **1.46×** |
|  | 9 | 1,873 | 2,686 | **1.43×** | 2,691 | **1.44×** |
|  | 19 | 1,728 | 2,566 | **1.49×** | 2,567 | **1.47×** |
| **Compression** | 1 | 759 | 760 | 1.00× | 771 | 1.01× |
|  | 3 | 452 | 461 | 1.02× | 465 | 1.03× |
|  | 9 | 115 | 109 | 0.95× | 112 | 0.96× |
|  | 19 | 4.9 | 4.6 | 0.94× | 4.7 | 1.02× |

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

.NET 11's `ZstandardEncoder` and `ZstandardDecoder` wrap the same libzstd. On arm64 they run at
NativeCompressions' speed, 0.98 to 1.02× of it. The one exception, level 19 compression under the JIT at
0.93×, is noise. On x64, under Windows 11, .NET's libzstd runs at 0.82 to 1.03× of NativeCompressions' speed.

Level 19 is noisy on both machines. Zstandard level 19 and LZ4 level 12 take 11 to 45 seconds a call, so
they are measured on three calls instead of ten. On arm64, NativeCompressions' own time moved by 5 % from
one job to the next (43.0 s, then 45.5 s), while .NET's and the managed code's moved by 1 to 2 %: read
that row as even. On x64, NativeCompressions took 39.2 s, then 39.7 s, and .NET 40.2 s, then 38.6 s.

## LZ4

Decompression runs at lz4's speed on large inputs: 2 to 4 % faster on arm64, up to 5 % slower on x64.
Compression of large inputs runs at 0.86 to 1.00× of lz4, level 1 furthest behind on x64.

| Decompression | | 1 | 2 | 3 | 6 | 9 | 12 |
|:--|:--|--:|--:|--:|--:|--:|--:|
| silesia.tar, one block | arm64 | 1.03× | 1.04× | 1.03× | 1.04× | 1.04× | 1.03× |
|  | x64 | 0.97× | 0.98× | 0.96× | 0.96× | 0.96× | 0.95× |
| silesia.tar, 64 KiB pages | arm64 | 1.04× | 1.03× | 1.02× | 1.02× | 1.02× | 1.02× |
|  | x64 | 0.97× | 0.97× | 0.95× | 0.95× | 0.96× | 1.00× |
| JSON records | arm64 | **1.10×** | **1.11×** | **1.10×** | **1.10×** | **1.10×** | 1.08× |
|  | x64 | 1.01× | 0.99× | 0.99× | 0.99× | 0.99× | 0.99× |

| Compression | | 1 | 2 | 3 | 6 | 9 | 12 |
|:--|:--|--:|--:|--:|--:|--:|--:|
| silesia.tar, one block | arm64 | 0.96× | 0.92× | 1.00× | 0.93× | 0.88× | 1.00× |
|  | x64 | 0.92× | 0.95× | 0.99× | 0.99× | 0.96× | 0.94× |
| silesia.tar, 64 KiB pages | arm64 | 0.95× | 0.92× | 0.95× | 0.92× | 0.87× | 0.86× |
|  | x64 | 0.97× | 0.94× | 0.97× | 0.97× | 0.97× | 0.92× |
| JSON records | arm64 | **1.24×** | **5.66×** | **3.87×** | **3.88×** | **3.38×** | **1.51×** |
|  | x64 | **1.14×** | 0.96× | 0.96× | 0.96× | 0.82× | 0.78× |

**The arm64 rows need a new run.** They were measured against lz4 1.10.0 through
`LZ4_compress_HC_extStateHC`, which clears 256 KiB of tables before every block. On the JSON records at
levels 2 to 12, that clearing is most of what the large ratios show. The x64 rows are against lz4 1.11.1
with its state kept from block to block (`LZ4_resetStreamHC_fast`, then `LZ4_compress_HC_continue`), as
the managed compressor keeps its tables.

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
| **Decompression** | 1 | 5,950 | 6,174 | 1.04× | 6,167 | 1.03× |
|  | 9 | 5,687 | 5,871 | 1.03× | 5,889 | 1.03× |
|  | 12 | 5,813 | 6,044 | 1.04× | 6,063 | 1.04× |
| **Compression** | 1 | 952 | 913 | 0.96× | 919 | 0.96× |
|  | 9 | 52 | 48 | 0.93× | 48 | 0.92× |
|  | 12 | 17.8 | 15.5 | 0.87× | 15.3 | 0.85× |

| x64 | Level | Native | JIT | JIT × | AOT | AOT × |
|:--|--:|--:|--:|--:|--:|--:|
| **Decompression** | 1 | 6,265 | 6,407 | 1.02× | 6,276 | 1.00× |
|  | 9 | 5,989 | 6,059 | 1.01× | 5,924 | 1.00× |
|  | 12 | 6,161 | 6,168 | 1.00× | 6,097 | 0.99× |
| **Compression** | 1 | 997 | 954 | 0.96× | 961 | 0.96× |
|  | 9 | 56 | 53 | 0.95× | 51 | 0.91× |
|  | 12 | 18.4 | 16.8 | 0.91× | 16.4 | 0.89× |

## Brotli

x64 only so far. On silesia.tar, the managed decoder is up to 1.25× as fast as .NET's brotli and the
compressor runs at 0.9 to 1.2× of it. On the JSON records the decoder runs at 0.9×, and the compressor at
0.8 to 1.1×, but for quality 9, where brotli spends its time preparing tables for each record.

**These ratios depend on the allocator.** brotli allocates its tables at every call. glibc hands it back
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

| Compression | 0 | 1 | 4 | 5 | 9 | 10 | 11 |
|:--|--:|--:|--:|--:|--:|--:|--:|
| silesia.tar sample, one stream | 0.97× | 1.04× | 0.94× | **1.14×** | **1.12×** | **1.10×** | 1.08× |
| JSON records | 1.08× | 1.03× | 0.85× | 0.83× | **37.9×** | 0.98× | 1.01× |

| Decompression | 1 | 4 | 5 | 9 | 11 |
|:--|--:|--:|--:|--:|--:|
| silesia.tar, one stream | **1.24×** | **1.21×** | **1.11×** | **1.14×** | 1.01× |
| silesia.tar, 64 KiB pages | **1.19×** | **1.12×** | **1.14×** | 1.09× | 1.02× |
| JSON records | 0.94× | 0.94× | 0.92× | 0.91× | 0.95× |

Each figure is the median of up to ten processes, and the compression ones move from process to process: at
quality 4 the sample came out between 0.9 and 1.9×, because brotli's own speed changes.
[The raw results](../bench/results/x64/linux/levels.md) have the ranges and every quality.

## XZ

x64 only so far. liblzma's buffer calls build and free their coder at every call, where the managed
compressor and decompressor keep theirs. That fixed cost is what the compression of small inputs shows.
On a large stream, compression runs at liblzma's speed or faster, and decompression at two thirds of it:
liblzma's decoder is written in x86-64 assembly, without branches. Built without that assembly, by the
same compiler, liblzma leads the managed decoder by 7 % on that file, not by 50 %. The managed decoder
leads on the JSON records at preset 9 alone, where liblzma allocates a 64 MiB dictionary for each. The
ratios of small inputs, too, depend on the system: under Windows 11, the records compressed 18.6× as fast at
preset 1.

| Compression | 0 | 1 | 3 | 6 | 9 |
|:--|--:|--:|--:|--:|--:|
| silesia.tar, one stream | **1.42×** | **1.25×** | 1.08× | 1.01× | 1.01× |
| silesia.tar, 64 KiB pages | **1.44×** | **1.19×** | **1.21×** | 1.03× | **1.35×** |
| JSON records | **1.68×** | **2.38×** | **5.78×** | **3.85×** | **22.4×** |

| Decompression | 0 | 1 | 3 | 6 | 9 |
|:--|--:|--:|--:|--:|--:|
| silesia.tar, one stream | 0.67× | 0.66× | 0.66× | 0.66× | 0.67× |
| silesia.tar, 64 KiB pages | 0.67× | 0.67× | 0.67× | 0.66× | 0.71× |
| JSON records | 0.78× | 0.77× | 0.78× | 0.79× | **1.59×** |

## zlib

x64 only so far. The zlib package writes streams of its own rather than zlib's bytes, so its compression
ratios differ too: from level 2 on they are within 0.7 % of zlib-ng's, and level 1 is a sixth or more
smaller, because it searches where zlib-ng's level 1 only writes fixed codes.

| Workload | Decompression | Compression |
|:--|--:|--:|
| silesia.tar, one stream | 1.09 to 1.19× | 0.74× at level 1, 0.87 to 0.93× from level 2 |
| JSON records | 1.35 to 1.44× | 0.83× at level 1, 1.46 to 1.79× from level 2 |

More tables, with the streaming decoder and records of several sizes, are in
[the zlib package's README](../src/ManagedCompressions.Zlib/README.md#speed).

## Very repetitive content

Long runs of zeros, or a pattern repeated for long, compress more slowly with 0.6.0 than with 0.5.0: some 3
to 4 times for XZ at presets 4 and 6, whose search now prepares eight positions ahead, which pays on ordinary
content, and can use only one of them here. zlib is slower too, at levels 4 to 9, on long runs of one byte.
The output is correct. The workloads above hold little such content.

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
between two processes on the same runtime ([results](../bench/results/x64/dotnet10/README.md)). arm64 has not
been measured on .NET 10 yet.

## How it was measured

There are two benchmarks.

**The level-by-level tables** come from `bench/ManagedCompressions.Bench`. It times the native and the
managed side in alternating rounds and reports each side's median; on x64 it also reports the speedup
taken round by round. A warm-up first lets the JIT reach its final, profiled code. The first round also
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
| .NET 10, Windows 11 | | [`dotnet10/`](../bench/results/x64/dotnet10/README.md) |
