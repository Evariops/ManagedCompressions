# zlib level by level, AMD Ryzen 9 7950X (x64), JIT

`bench/ManagedCompressions.Bench`: zlib-ng twice, through the calls .NET 11's `ZLibEncoder.TryCompress` and
`ZLibDecoder.TryDecompress` make (a stream initialized, one `deflate(Z_FINISH)` or `inflate` over the whole
record, the stream ended), in the zlib format with a window of 15 bits and a memory level of 8, against a
`ZlibCompressor` and a `ZlibDecompressor` kept from record to record. Timed in alternating rounds on one
thread, in MB/s of uncompressed data, each figure the median of its rounds. × is the managed speedup over
the native one, taken round by round, with its 95% interval; an interval covers its own process only.

- **zlib** is the zlib-ng 2.2.5 .NET 10 and .NET 11 ship in `System.IO.Compression.Native`, through its
  `CompressionNative_*` exports: what `DeflateStream`, `ZLibStream`, `GZipStream` and .NET 11's encoders
  and decoders run. The managed compressor writes its bytes.
- **zlibng** is zlib-ng 2.3.3, the latest, built with MSVC from its sources by its own CMake build
  (`tools/native-ref/build-zlib-ng.sh`), every instruction set it knows compiled in and picked at run
  time (AVX2, AVX-512, VPCLMULQDQ), through its native API. At the end of the input, its match search
  stops at the first match that reaches it, the nearest, where 2.2.5 searches on and may take a farther
  one: on the 64 KiB pages, whose ends are many, its bytes differ from 2.2.5's, and so from the managed
  compressor's (≠), at the same ratio to the third decimal.

The machine is an AMD Ryzen 9 7950X (Zen 4, x86-64 with AVX-512) under Windows 11 (build 26300), .NET
11.0.0. The process runs at a high priority, its timed thread kept on logical processor 2.

```sh
tools/native-ref/build-zlib-ng.sh
dotnet run -c Release -f net11.0 --project bench/ManagedCompressions.Bench -- --codecs zlib,zlibng --seconds 3 --core 2
```

On the JSON records, where each call sets up and ends a zlib-ng stream for some 800 bytes, the 2.3.3
built here compresses at 0.37 to 0.64 times the speed of .NET's 2.2.5 at levels 1 to 6, where on
silesia.tar it compresses at 0.99 to 1.13 times its speed.

### zlib-ng 2.2.5 (.NET), silesia

| level | ratio native | ratio managed | compression native | compression managed | × | decompression native | decompression managed | × |
|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| 1 | 2.252 | 2.252 | 339 | 374 | 1.10× (1.06–1.13) | 1008 | 1132 | 1.13× (1.12–1.16) |
| 2 | 2.815 | 2.815 | 218 | 230 | 1.05× (1.05–1.07) | 1076 | 1227 | 1.14× (1.14–1.15) |
| 4 | 3.014 | 3.014 | 147 | 159 | 1.08× (1.08–1.08) | 1183 | 1336 | 1.13× (1.13–1.13) |
| 6 | 3.075 | 3.075 | 91.6 | 99.8 | 1.09× (1.08–1.13) | 1179 | 1333 | 1.14× (1.12–1.14) |
| 9 | 3.136 | 3.136 | 39.2 | 46.8 | 1.16× (1.09–1.21) | 1246 | 1387 | 1.11× (1.11–1.12) |

### zlib-ng 2.2.5 (.NET), silesia-64k

| level | ratio native | ratio managed | compression native | compression managed | × | decompression native | decompression managed | × |
|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| 1 | 2.202 | 2.202 | 393 | 417 | 1.06× (1.06–1.06) | 1032 | 1161 | 1.12× (1.11–1.12) |
| 2 | 2.740 | 2.740 | 199 | 208 | 1.04× (1.02–1.07) | 953 | 1114 | 1.17× (1.15–1.21) |
| 4 | 2.902 | 2.902 | 147 | 145 | 1.01× (0.97–1.02) | 1090 | 1244 | 1.14× (1.14–1.14) |
| 6 | 2.953 | 2.953 | 98.7 | 108 | 1.09× (1.07–1.13) | 992 | 1139 | 1.14× (1.12–1.16) |
| 9 | 3.008 | 3.008 | 46.1 | 53.1 | 1.16× (1.14–1.22) | 1074 | 1225 | 1.14× (1.11–1.16) |

### zlib-ng 2.2.5 (.NET), github

| level | ratio native | ratio managed | compression native | compression managed | × | decompression native | decompression managed | × |
|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| 1 | 2.488 | 2.488 | 282 | 326 | 1.16× (1.15–1.16) | 930 | 1195 | 1.29× (1.29–1.29) |
| 2 | 3.097 | 3.097 | 109 | 111 | 1.01× (1.00–1.02) | 421 | 505 | 1.20× (1.20–1.20) |
| 4 | 3.131 | 3.131 | 96.7 | 105 | 1.08× (1.07–1.09) | 431 | 516 | 1.20× (1.20–1.20) |
| 6 | 3.154 | 3.154 | 88.3 | 102 | 1.15× (1.15–1.17) | 432 | 521 | 1.20× (1.20–1.21) |
| 9 | 3.179 | 3.179 | 80.9 | 93.7 | 1.15× (1.15–1.16) | 430 | 533 | 1.24× (1.24–1.24) |

### zlib-ng 2.3.3 (built), silesia

| level | ratio native | ratio managed | compression native | compression managed | × | decompression native | decompression managed | × |
|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| 1 | 2.252 | 2.252 | 383 | 408 | 1.07× (1.06–1.07) | 983 | 1194 | 1.22× (1.21–1.22) |
| 2 | 2.815 | 2.815 | 215 | 217 | 1.01× (0.96–1.10) | 945 | 1159 | 1.23× (1.18–1.26) |
| 4 | 3.014 | 3.014 | 146 | 147 | 1.01× (0.99–1.01) | 1115 | 1348 | 1.21× (1.21–1.21) |
| 6 | 3.075 | 3.075 | 93.6 | 100 | 1.07× (1.05–1.10) | 1030 | 1239 | 1.24× (1.18–1.30) |
| 9 | 3.136 | 3.136 | 41.8 | 44.6 | 1.10× (1.05–1.11) | 1076 | 1333 | 1.21× (1.17–1.23) |

### zlib-ng 2.3.3 (built), silesia-64k

| level | ratio native | ratio managed | compression native | compression managed | × | decompression native | decompression managed | × |
|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| 1 | 2.202 | 2.202 | 367 | 412 | 1.13× (1.12–1.16) | 957 | 1147 | 1.20× (1.18–1.21) |
| 2 | 2.740 | 2.740 ≠ | 200 | 201 ≠ | 1.01× (1.00–1.03) | 891 | 1087 | 1.22× (1.18–1.23) |
| 4 | 2.902 | 2.902 ≠ | 137 | 146 ≠ | 1.07× (1.07–1.08) | 1009 | 1232 | 1.22× (1.22–1.23) |
| 6 | 2.953 | 2.953 ≠ | 103 | 109 ≠ | 1.07× (1.03–1.08) | 990 | 1188 | 1.23× (1.14–1.25) |
| 9 | 3.008 | 3.008 ≠ | 48.1 | 51.8 ≠ | 1.07× (1.05–1.09) | 1031 | 1254 | 1.22× (1.21–1.23) |

### zlib-ng 2.3.3 (built), github

| level | ratio native | ratio managed | compression native | compression managed | × | decompression native | decompression managed | × |
|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| 1 | 2.488 | 2.488 | 104 | 336 | 3.23× (3.22–3.24) | 888 | 1237 | 1.40× (1.39–1.40) |
| 2 | 3.097 | 3.097 | 67.4 | 116 | 1.71× (1.70–1.72) | 417 | 518 | 1.24× (1.24–1.24) |
| 4 | 3.131 | 3.131 | 57.7 | 104 | 1.78× (1.77–1.79) | 420 | 522 | 1.24× (1.24–1.24) |
| 6 | 3.154 | 3.154 | 56.5 | 101 | 1.79× (1.78–1.80) | 422 | 522 | 1.24× (1.23–1.24) |
| 9 | 3.179 | 3.179 | 86.5 | 89.2 | 1.03× (1.03–1.04) | 409 | 517 | 1.26× (1.26–1.27) |

Throughputs in MB/s of uncompressed data (10^6 bytes a second), median of the rounds; a crowd's (a set named `x N`) are N threads' together. × is the managed speedup over the native one, paired round by round, with its 95% interval where measured. Decompression decodes the native side's output at each level. ≠ marks an output that differs from the native one where it should not, or that does not read back.
