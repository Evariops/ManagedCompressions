# silesia.tar with BenchmarkDotNet

`bench/ManagedCompressions.Benchmarks`, after NativeCompressions' own (sandbox/Benchmark/AllCompressDecompress.cs):
silesia.tar (211,948,032 bytes) compressed or decompressed whole by one call. Ratio is a case's mean over
its group's native case, the first: below 1.00 is faster. Payload is the compressed size, or the
content's. Every decoder reads the native output, which the managed compressors write too, but at LZ4's level
9: NativeCompressions 1.3.5 ships lz4 1.11.1, and the managed compressor writes 1.12.0's bytes.

**Machine: Apple M4 Pro, arm64 (AArch64), macOS.** The x64 results are in
[`../x64/benchmarkdotnet-silesia.md`](../x64/benchmarkdotnet-silesia.md).

- **Zstandard:** levels 1, 3 (the default), 9 and 19, against NativeCompressions and .NET 11's
  `ZstandardEncoder` and `ZstandardDecoder`.
- **LZ4:** levels 1 (`LZ4_compress_default`), 9 (lz4's default high-compression level) and 12. The block
  API of NativeCompressions has no level, so its levels 9 and 12 call `LZ4_compress_HC` through its public
  interop, `LZ4NativeMethods`.
- **Brotli:** qualities 1, 4 (the default) and 9, against .NET's `BrotliEncoder` and `BrotliDecoder`, the
  baseline of their groups.
- **Brotli and GZip,** .NET's, at their default levels, for scale against Zstandard's default.

Brotli's compression was measured on 2026-12-31, with the arm64 changes after 0.6.0, the rest on 2026-12-30 with
0.6.0.

Each case runs 3 warm-up and 10 measured calls, except Zstandard's level 19 and LZ4's level 12, which take
12 to 45 seconds a call: 1 warm-up and 3 measured calls.

```
BenchmarkDotNet v0.16.0-preview.2, macOS 27.3.1 (26C91) [Darwin 27.3.0]
Apple M4 Pro, 1 CPU, 14 logical and 14 physical cores
Memory: 48 GB Total, 3.46 GB Available
.NET SDK 11.0.101
  [Host]           : .NET 11.0.1 (11.0.1, 11.0.126.57004), Arm64 RyuJIT armv8.0-a
  JIT, dynamic PGO : .NET 11.0.1 (11.0.1, 11.0.126.57004), Arm64 RyuJIT armv8.0-a
  Native AOT       : .NET 11.0.1, Arm64 NativeAOT armv8.0-a
```

## JIT, dynamic PGO

The runtime's default. A `[GlobalSetup]` first runs the managed codec over the first MiB of silesia.tar, in
four passes of 40 rounds with a pause after each, as a running service would have it. The tiered JIT
recompiles a method twice with dynamic PGO, instrumented and then optimized, after 30 calls each time;
BenchmarkDotNet makes 7 to 16 calls here, so a method that one call runs once, as LZ4's compressor is,
would otherwise be measured instrumented.

| Method | Level | Mean | Ratio | Payload | Allocated |
|:--|--:|--:|--:|--:|--:|
| NativeCompressions Zstandard Compress | 1 | 275.69 ms | 1.00 | 69.8MB | - |
| ManagedCompressions.Zstd Compress | 1 | 273.91 ms | 0.99 | 69.8MB | - |
| .NET ZstandardEncoder Compress | 1 | 274.50 ms | 1.00 | 69.8MB | - |
| | | | | | |
| NativeCompressions Zstandard Compress | 3 | 465.62 ms | 1.00 | 63.07MB | - |
| ManagedCompressions.Zstd Compress | 3 | 455.10 ms | 0.98 | 63.07MB | - |
| .NET ZstandardEncoder Compress | 3 | 466.17 ms | 1.00 | 63.07MB | - |
| | | | | | |
| NativeCompressions Zstandard Compress | 9 | 1,793.97 ms | 1.00 | 56.34MB | - |
| ManagedCompressions.Zstd Compress | 9 | 1,862.65 ms | 1.04 | 56.34MB | - |
| .NET ZstandardEncoder Compress | 9 | 1,809.42 ms | 1.01 | 56.34MB | - |
| | | | | | |
| NativeCompressions Zstandard Decompress | 1 | 104.95 ms | 1.00 | 202.13MB | - |
| ManagedCompressions.Zstd Decompress | 1 | 89.31 ms | 0.85 | 202.13MB | - |
| .NET ZstandardDecoder Decompress | 1 | 114.79 ms | 1.09 | 202.13MB | - |
| | | | | | |
| NativeCompressions Zstandard Decompress | 3 | 114.42 ms | 1.00 | 202.13MB | - |
| ManagedCompressions.Zstd Decompress | 3 | 87.13 ms | 0.76 | 202.13MB | - |
| .NET ZstandardDecoder Decompress | 3 | 126.24 ms | 1.10 | 202.13MB | - |
| | | | | | |
| NativeCompressions Zstandard Decompress | 9 | 101.87 ms | 1.00 | 202.13MB | - |
| ManagedCompressions.Zstd Decompress | 9 | 78.34 ms | 0.77 | 202.13MB | - |
| .NET ZstandardDecoder Decompress | 9 | 112.12 ms | 1.10 | 202.13MB | - |
| | | | | | |
| NativeCompressions Zstandard Compress | 19 | 40,031.29 ms | 1.00 | 50.4MB | 360 B |
| ManagedCompressions.Zstd Compress | 19 | 36,116.90 ms | 0.90 | 50.4MB | 360 B |
| .NET ZstandardEncoder Compress | 19 | 42,117.35 ms | 1.05 | 50.4MB | 360 B |
| | | | | | |
| NativeCompressions Zstandard Decompress | 19 | 109.19 ms | 1.00 | 202.13MB | - |
| ManagedCompressions.Zstd Decompress | 19 | 83.30 ms | 0.76 | 202.13MB | - |
| .NET ZstandardDecoder Decompress | 19 | 120.26 ms | 1.10 | 202.13MB | - |
| | | | | | |
| NativeCompressions LZ4 Compress(Block) | 1 | 214.14 ms | 1.00 | 95.65MB | - |
| ManagedCompressions.Lz4 Compress(Block) | 1 | 205.42 ms | 0.96 | 95.65MB | - |
| | | | | | |
| NativeCompressions LZ4 Compress(Block) | 9 | 4,007.86 ms | 1.00 | 74.28MB | - |
| ManagedCompressions.Lz4 Compress(Block) | 9 | 3,625.42 ms | 0.90 | 74.28MB | - |
| | | | | | |
| NativeCompressions LZ4 Decompress(Block) | 1 | 36.51 ms | 1.00 | 202.13MB | - |
| ManagedCompressions.Lz4 Decompress(Block) | 1 | 31.84 ms | 0.87 | 202.13MB | - |
| | | | | | |
| NativeCompressions LZ4 Decompress(Block) | 9 | 38.97 ms | 1.00 | 202.13MB | - |
| ManagedCompressions.Lz4 Decompress(Block) | 9 | 33.76 ms | 0.87 | 202.13MB | - |
| | | | | | |
| NativeCompressions LZ4 Compress(Block) | 12 | 10,984.20 ms | 1.00 | 73.69MB | - |
| ManagedCompressions.Lz4 Compress(Block) | 12 | 10,549.35 ms | 0.96 | 73.69MB | - |
| | | | | | |
| NativeCompressions LZ4 Decompress(Block) | 12 | 37.81 ms | 1.00 | 202.13MB | - |
| ManagedCompressions.Lz4 Decompress(Block) | 12 | 32.89 ms | 0.87 | 202.13MB | - |
| | | | | | |
| .NET BrotliEncoder TryCompress | 1 | 568.3 ms | 1.00 | 70.1MB | - |
| ManagedCompressions.Brotli Compress | 1 | 446.8 ms | 0.79 | 70.1MB | - |
| | | | | | |
| .NET BrotliEncoder TryCompress | 4 | 1,165.8 ms | 1.00 | 61.18MB | - |
| ManagedCompressions.Brotli Compress | 4 | 1,138.5 ms | 0.98 | 61.18MB | - |
| | | | | | |
| .NET BrotliEncoder TryCompress | 9 | 9,954.8 ms | 1.00 | 54.08MB | - |
| ManagedCompressions.Brotli Compress | 9 | 7,619.7 ms | 0.77 | 54.08MB | - |
| | | | | | |
| .NET BrotliDecoder TryDecompress | 1 | 388.8 ms | 1.00 | 202.13MB | - |
| ManagedCompressions.Brotli Decompress | 1 | 292.2 ms | 0.75 | 202.13MB | - |
| | | | | | |
| .NET BrotliDecoder TryDecompress | 4 | 306.0 ms | 1.00 | 202.13MB | - |
| ManagedCompressions.Brotli Decompress | 4 | 225.9 ms | 0.74 | 202.13MB | - |
| | | | | | |
| .NET BrotliDecoder TryDecompress | 9 | 288.4 ms | 1.00 | 202.13MB | - |
| ManagedCompressions.Brotli Decompress | 9 | 229.4 ms | 0.80 | 202.13MB | - |
| | | | | | |
| NativeCompressions Zstandard Compress(Default) | – | 465.7 ms | 1.00 | 63.07MB | - |
| BrotliEncoder TryCompress(Default) | – | 1,158.6 ms | 2.49 | 61.18MB | - |
| GZipStream Compress(Level: Optimal) | – | 1,646.4 ms | 3.54 | 65.72MB | 296 B |
| | | | | | |
| NativeCompressions Zstandard Decompress(Default) | – | 114.7 ms | 1.00 | 202.13MB | - |
| BrotliDecoder TryDecompress(Default) | – | 306.6 ms | 2.67 | 202.13MB | - |
| GZipStream Decompress(Level: Optimal) | – | 263.2 ms | 2.30 | 202.13MB | 432 B |

## Native AOT

The same code compiled ahead of time: no tiers, no profile.

| Method | Level | Mean | Ratio | Payload | Allocated |
|:--|--:|--:|--:|--:|--:|
| NativeCompressions Zstandard Compress | 1 | 276.10 ms | 1.00 | 69.8MB | - |
| ManagedCompressions.Zstd Compress | 1 | 270.59 ms | 0.98 | 69.8MB | - |
| .NET ZstandardEncoder Compress | 1 | 275.83 ms | 1.00 | 69.8MB | - |
| | | | | | |
| NativeCompressions Zstandard Compress | 3 | 464.84 ms | 1.00 | 63.07MB | - |
| ManagedCompressions.Zstd Compress | 3 | 451.25 ms | 0.97 | 63.07MB | - |
| .NET ZstandardEncoder Compress | 3 | 468.83 ms | 1.01 | 63.07MB | - |
| | | | | | |
| NativeCompressions Zstandard Compress | 9 | 1,794.50 ms | 1.00 | 56.34MB | - |
| ManagedCompressions.Zstd Compress | 9 | 1,849.00 ms | 1.03 | 56.34MB | - |
| .NET ZstandardEncoder Compress | 9 | 1,805.68 ms | 1.01 | 56.34MB | - |
| | | | | | |
| NativeCompressions Zstandard Decompress | 1 | 105.03 ms | 1.00 | 202.13MB | - |
| ManagedCompressions.Zstd Decompress | 1 | 88.57 ms | 0.84 | 202.13MB | - |
| .NET ZstandardDecoder Decompress | 1 | 115.30 ms | 1.10 | 202.13MB | - |
| | | | | | |
| NativeCompressions Zstandard Decompress | 3 | 114.83 ms | 1.00 | 202.13MB | - |
| ManagedCompressions.Zstd Decompress | 3 | 87.25 ms | 0.76 | 202.13MB | - |
| .NET ZstandardDecoder Decompress | 3 | 126.43 ms | 1.10 | 202.13MB | - |
| | | | | | |
| NativeCompressions Zstandard Decompress | 9 | 101.72 ms | 1.00 | 202.13MB | - |
| ManagedCompressions.Zstd Decompress | 9 | 78.48 ms | 0.77 | 202.13MB | - |
| .NET ZstandardDecoder Decompress | 9 | 112.29 ms | 1.10 | 202.13MB | - |
| | | | | | |
| NativeCompressions Zstandard Compress | 19 | 39,866.22 ms | 1.00 | 50.4MB | - |
| ManagedCompressions.Zstd Compress | 19 | 36,646.84 ms | 0.92 | 50.4MB | 424 B |
| .NET ZstandardEncoder Compress | 19 | 40,779.09 ms | 1.02 | 50.4MB | 424 B |
| | | | | | |
| NativeCompressions Zstandard Decompress | 19 | 108.67 ms | 1.00 | 202.13MB | - |
| ManagedCompressions.Zstd Decompress | 19 | 83.57 ms | 0.77 | 202.13MB | - |
| .NET ZstandardDecoder Decompress | 19 | 120.57 ms | 1.11 | 202.13MB | - |
| | | | | | |
| NativeCompressions LZ4 Compress(Block) | 1 | 213.79 ms | 1.00 | 95.65MB | - |
| ManagedCompressions.Lz4 Compress(Block) | 1 | 203.31 ms | 0.95 | 95.65MB | - |
| | | | | | |
| NativeCompressions LZ4 Compress(Block) | 9 | 4,003.57 ms | 1.00 | 74.28MB | - |
| ManagedCompressions.Lz4 Compress(Block) | 9 | 3,570.92 ms | 0.89 | 74.28MB | - |
| | | | | | |
| NativeCompressions LZ4 Decompress(Block) | 1 | 36.67 ms | 1.00 | 202.13MB | - |
| ManagedCompressions.Lz4 Decompress(Block) | 1 | 32.23 ms | 0.88 | 202.13MB | - |
| | | | | | |
| NativeCompressions LZ4 Decompress(Block) | 9 | 39.14 ms | 1.00 | 202.13MB | - |
| ManagedCompressions.Lz4 Decompress(Block) | 9 | 33.94 ms | 0.87 | 202.13MB | - |
| | | | | | |
| NativeCompressions LZ4 Compress(Block) | 12 | 10,960.84 ms | 1.00 | 73.69MB | - |
| ManagedCompressions.Lz4 Compress(Block) | 12 | 10,736.85 ms | 0.98 | 73.69MB | 424 B |
| | | | | | |
| NativeCompressions LZ4 Decompress(Block) | 12 | 37.79 ms | 1.00 | 202.13MB | - |
| ManagedCompressions.Lz4 Decompress(Block) | 12 | 33.18 ms | 0.88 | 202.13MB | - |
| | | | | | |
| .NET BrotliEncoder TryCompress | 1 | 559.9 ms | 1.00 | 70.1MB | - |
| ManagedCompressions.Brotli Compress | 1 | 446.5 ms | 0.80 | 70.1MB | - |
| | | | | | |
| .NET BrotliEncoder TryCompress | 4 | 1,163.5 ms | 1.00 | 61.18MB | - |
| ManagedCompressions.Brotli Compress | 4 | 1,118.3 ms | 0.96 | 61.18MB | - |
| | | | | | |
| .NET BrotliEncoder TryCompress | 9 | 9,966.2 ms | 1.00 | 54.08MB | - |
| ManagedCompressions.Brotli Compress | 9 | 7,521.3 ms | 0.75 | 54.08MB | - |
| | | | | | |
| .NET BrotliDecoder TryDecompress | 1 | 388.3 ms | 1.00 | 202.13MB | - |
| ManagedCompressions.Brotli Decompress | 1 | 290.5 ms | 0.75 | 202.13MB | - |
| | | | | | |
| .NET BrotliDecoder TryDecompress | 4 | 305.9 ms | 1.00 | 202.13MB | - |
| ManagedCompressions.Brotli Decompress | 4 | 224.2 ms | 0.73 | 202.13MB | - |
| | | | | | |
| .NET BrotliDecoder TryDecompress | 9 | 307.3 ms | 1.00 | 202.13MB | - |
| ManagedCompressions.Brotli Decompress | 9 | 221.8 ms | 0.72 | 202.13MB | - |
| | | | | | |
| NativeCompressions Zstandard Compress(Default) | – | 465.8 ms | 1.00 | 63.07MB | - |
| BrotliEncoder TryCompress(Default) | – | 1,172.7 ms | 2.52 | 61.18MB | - |
| GZipStream Compress(Level: Optimal) | – | 1,647.8 ms | 3.54 | 65.72MB | 296 B |
| | | | | | |
| NativeCompressions Zstandard Decompress(Default) | – | 114.6 ms | 1.00 | 202.13MB | - |
| BrotliDecoder TryDecompress(Default) | – | 306.2 ms | 2.67 | 202.13MB | - |
| GZipStream Decompress(Level: Optimal) | – | 263.7 ms | 2.30 | 202.13MB | 432 B |
