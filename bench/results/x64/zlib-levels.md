# zlib level by level, AMD Ryzen 9 7950X (x64), JIT

`bench/ManagedCompressions.Bench`: zlib-ng, the zlib .NET 11 ships in System.IO.Compression.Native, through
the calls .NET 11's `TryCompress` and `TryDecompress` make (`deflateInit2`, `deflate(Z_FINISH)` and
`deflateEnd`; `inflateInit2`, `inflate` and `inflateEnd`), each stream initialized and ended in its call,
against a `ZlibCompressor` and a `ZlibDecompressor` kept from record to record, in the zlib format. Timed
in alternating rounds on one thread, in MB/s of uncompressed data, each figure the median of its rounds.
× is the managed speedup over the native one, taken round by round, with its 95% interval; an interval
covers its own process only.

The machine is an AMD Ryzen 9 7950X (Zen 4, x86-64 with AVX-512) under Windows 11 (build 26300), .NET
11.0.0. The process runs at a high priority, its timed thread kept on logical processor 2.

```sh
dotnet run -c Release -f net11.0 --project bench/ManagedCompressions.Bench -- --codecs zlib --seconds 3 --core 2
```

The managed compressor writes its own streams, not zlib-ng's bytes: the ratios differ, and its streams
are checked by decoding them with zlib-ng. Its level 1 searches more than zlib-ng's, which writes fixed
codes only: 18 to 21 % smaller, and slower. Decompression decodes zlib-ng's streams on both sides.

### zlib, silesia

| level | ratio native | ratio managed | compression native | compression managed | × | decompression native | decompression managed | × |
|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| 1 | 2.252 | 2.658 | 373 | 311 | 0.84× (0.80–0.86) | 1076 | 1134 | 1.06× (1.05–1.06) |
| 2 | 2.815 | 2.854 | 218 | 205 | 0.94× (0.94–0.95) | 1051 | 1234 | 1.18× (1.15–1.19) |
| 4 | 3.014 | 3.017 | 124 | 138 | 1.06× (1.01–1.20) | 1127 | 1344 | 1.18× (1.17–1.18) |
| 6 | 3.075 | 3.082 | 94.5 | 105 | 1.08× (1.08–1.11) | 1207 | 1422 | 1.18× (1.18–1.18) |
| 9 | 3.136 | 3.131 | 41.1 | 41.2 | 1.00× (1.00–1.01) | 1237 | 1452 | 1.17× (1.17–1.18) |

### zlib, silesia-64k

| level | ratio native | ratio managed | compression native | compression managed | × | decompression native | decompression managed | × |
|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| 1 | 2.202 | 2.604 | 386 | 307 | 0.80× (0.80–0.82) | 1010 | 1204 | 1.19× (1.18–1.21) |
| 2 | 2.740 | 2.772 | 213 | 206 | 0.96× (0.96–0.97) | 1005 | 1184 | 1.18× (1.17–1.18) |
| 4 | 2.902 | 2.910 | 140 | 144 | 1.03× (0.96–1.04) | 1038 | 1145 | 1.13× (1.03–1.18) |
| 6 | 2.953 | 2.970 | 96.3 | 100 | 1.01× (0.96–1.10) | 1021 | 1254 | 1.20× (1.17–1.24) |
| 9 | 3.008 | 3.006 | 40.7 | 43.8 | 1.08× (1.07–1.08) | 984 | 1219 | 1.19× (1.15–1.23) |

### zlib, github

| level | ratio native | ratio managed | compression native | compression managed | × | decompression native | decompression managed | × |
|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| 1 | 2.488 | 3.022 | 235 | 166 | 0.70× (0.70–0.71) | 909 | 1338 | 1.47× (1.47–1.48) |
| 2 | 3.097 | 3.125 | 110 | 170 | 1.54× (1.52–1.56) | 422 | 656 | 1.55× (1.55–1.56) |
| 4 | 3.131 | 3.135 | 95.4 | 160 | 1.67× (1.66–1.69) | 424 | 654 | 1.54× (1.54–1.55) |
| 6 | 3.154 | 3.154 | 87.2 | 139 | 1.59× (1.57–1.61) | 429 | 662 | 1.54× (1.54–1.55) |
| 9 | 3.179 | 3.179 | 80.0 | 140 | 1.75× (1.74–1.76) | 421 | 662 | 1.57× (1.57–1.57) |

Throughputs in MB/s of uncompressed data (10^6 bytes a second), median of the rounds; a crowd's (a set named `x N`) are N threads' together. × is the managed speedup over the native one, paired round by round, with its 95% interval where measured. Decompression decodes the native side's output at each level. ≠ marks an output that differs from the native one where it should not, or that does not read back.
