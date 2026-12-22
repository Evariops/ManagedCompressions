# Level by level under Linux, AMD Ryzen 9 7950X (x64), JIT

`bench/ManagedCompressions.Bench`, on 2026-12-22, at 8dc041a: the native libraries against the managed
codecs, timed in alternating rounds on one thread, in MB/s of uncompressed data, each figure the median of
its rounds. × is the managed speed over the native one, paired round by round.

| Codec | Native side |
|:--|:--|
| Zstandard | libzstd 1.6.0, of NativeCompressions.Zstandard 1.3.4, whose linux-x64 build is GCC 10.5's |
| LZ4 | lz4 1.11.1, of NativeCompressions.LZ4 1.3.4, GCC 10.5 too |
| Brotli | brotli 1.1.1, the one .NET 11.0.1 ships, built with clang 22.1 |
| XZ | liblzma 5.8.5, built with GCC 16.2 by `tools/native-ref/build-xz.sh`, its x86-64 assembly decoder included |
| zlib | zlib-ng, the one .NET 11.0.1 ships, built with clang 22.1 |

The calls and the workloads are those of [the performance page](../../../../docs/performance.md). The
machine is an AMD Ryzen 9 7950X (Zen 4, x86-64 with AVX-512) under Linux 7.3.9 (Bluefin, glibc 2.44), .NET
11.0.1, its frequency governor on `performance`:

```sh
taskset -c 10-13 dotnet run -c Release -f net11.0 --project bench/ManagedCompressions.Bench -- --codecs zstd,xz,lz4,zlib,brotli --seconds 3
```

**The machine was not idle.** Other programs ran on it, lightly while Zstandard, XZ, LZ4 and zlib were
measured, heavily for the end of Brotli and for everything measured more than once. The two sides
alternate, so that a steady load weighs on both, but a case can still come out wrong: brotli's JSON records
at quality 4 gave 0.58× once, and 0.84 to 0.87× in the nine other processes. The cases of Brotli, but for
quality 11 on the 211 MB of silesia.tar, and those of LZ4 on the JSON records and at levels 9 and 12, were
therefore measured again in several processes. Read their speeds in MB/s with that load in mind: the × is
what they are for.

- **`(0.89–0.91)`** is the 95 % interval of the × in its one process.
- **`(0.90–0.92; 7)`** is the lowest and the highest × of 7 processes, and the figures before it their
  medians.

Brotli's native side has two speeds of its own. It allocates its tables at every call, which costs little
when glibc hands back memory it has kept, and much when it gets it from the system and returns it. glibc's
settings show both, in the same case, on compression:

| Case | `MALLOC_MMAP_THRESHOLD_=1073741824`, `MALLOC_TRIM_THRESHOLD_=4294967296`: memory kept | `MALLOC_MMAP_THRESHOLD_=16384`, `MALLOC_TRIM_THRESHOLD_=0`: returned |
|:--|--:|--:|
| JSON records, quality 5 | 52.1 MB/s, managed 0.83× | 3.3 MB/s, managed 13.1× |
| JSON records, quality 4 | 54.3 MB/s, managed 0.85× | 4.7 MB/s, managed 9.8× |
| 64 KiB pages, quality 1 | 393 MB/s, managed 1.00× | 223 MB/s, managed 1.77× |

With the default settings a process gets either: the pages at quality 1 took 374 MB/s in one, and 250 to 274
in three others. The managed compressor keeps its tables, and its speed does not change.

The results under Windows 11, on the same machine, against older native libraries built otherwise, are in
[`levels.md`](../levels.md), [`xz-levels.md`](../xz-levels.md), [`zlib-levels.md`](../zlib-levels.md) and
[`brotli-compression.md`](../brotli-compression.md).

### zstd, silesia

| level | ratio native | ratio managed | compression native | compression managed | × | decompression native | decompression managed | × |
|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| 1 | 2.896 | 2.896 | 696 | 704 | 1.01× (1.01–1.01) | 2338 | 2085 | 0.89× (0.89–0.89) |
| 3 | 3.205 | 3.205 | 422 | 425 | 1.01× (1.00–1.01) | 2126 | 1937 | 0.91× (0.91–0.91) |
| 5 | 3.378 | 3.378 | 210 | 207 | 0.99× (0.98–0.99) | 2112 | 1923 | 0.91× (0.91–0.91) |
| 7 | 3.518 | 3.518 | 137 | 137 | 1.00× (0.99–1.02) | 2280 | 2067 | 0.91× (0.91–0.91) |
| 9 | 3.588 | 3.588 | 107 | 109 | 1.02× (1.01–1.03) | 2311 | 2083 | 0.90× (0.90–0.90) |
| 13 | 3.674 | 3.674 | 23.8 | 23.4 | 1.04× (0.83–1.07) | 2379 | 2134 | 0.89× (0.89–0.90) |
| 16 | 3.834 | 3.834 | 11.4 | 11.3 | 0.98× (0.97–1.00) | 2285 | 2062 | 0.90× (0.90–0.90) |
| 19 | 4.011 | 4.011 | 5.37 | 5.71 | 1.05× (1.05–1.06) | 2168 | 1966 | 0.90× (0.90–0.91) |

### zstd, silesia-64k

| level | ratio native | ratio managed | compression native | compression managed | × | decompression native | decompression managed | × |
|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| 1 | 2.763 | 2.763 | 670 | 687 | 1.03× (1.02–1.03) | 2106 | 1882 | 0.89× (0.89–0.90) |
| 3 | 2.882 | 2.882 | 489 | 488 | 1.00× (0.99–1.00) | 2019 | 1817 | 0.90× (0.90–0.90) |
| 5 | 2.980 | 2.980 | 200 | 196 | 0.98× (0.98–0.98) | 1838 | 1666 | 0.91× (0.90–0.91) |
| 7 | 3.056 | 3.056 | 124 | 124 | 1.00× (0.99–1.00) | 1986 | 1798 | 0.90× (0.90–0.91) |
| 9 | 3.078 | 3.078 | 93.8 | 101 | 1.06× (0.93–1.20) | 1901 | 1706 | 0.91× (0.89–0.91) |
| 13 | 3.099 | 3.099 | 28.6 | 28.2 | 0.99× (0.98–0.99) | 1793 | 1628 | 0.90× (0.89–0.94) |
| 16 | 3.244 | 3.244 | 12.5 | 13.5 | 1.09× (1.07–1.09) | 1711 | 1558 | 0.91× (0.91–0.91) |
| 19 | 3.258 | 3.258 | 6.13 | 6.60 | 1.08× (1.08–1.10) | 1713 | 1559 | 0.91× (0.91–0.91) |

### zstd, github

| level | ratio native | ratio managed | compression native | compression managed | × | decompression native | decompression managed | × |
|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| 1 | 2.866 | 2.866 | 335 | 429 | 1.28× (1.28–1.29) | 940 | 1044 | 1.11× (1.11–1.11) |
| 3 | 2.992 | 2.992 | 305 | 350 | 1.15× (1.14–1.15) | 665 | 723 | 1.09× (1.08–1.09) |
| 5 | 3.019 | 3.019 | 194 | 203 | 1.04× (1.04–1.06) | 666 | 727 | 1.09× (1.09–1.09) |
| 7 | 3.019 | 3.019 | 184 | 190 | 1.03× (1.02–1.05) | 668 | 727 | 1.09× (1.09–1.09) |
| 9 | 3.019 | 3.019 | 127 | 154 | 1.22× (1.21–1.23) | 670 | 726 | 1.08× (1.08–1.08) |
| 13 | 3.070 | 3.070 | 41.5 | 43.0 | 1.03× (1.03–1.04) | 682 | 752 | 1.10× (1.10–1.10) |
| 16 | 3.063 | 3.063 | 12.7 | 13.9 | 1.10× (1.09–1.10) | 681 | 744 | 1.09× (1.09–1.09) |
| 19 | 3.070 | 3.070 | 9.83 | 10.9 | 1.11× (1.11–1.12) | 681 | 754 | 1.11× (1.11–1.11) |

### zstd, github-dict

| level | ratio native | ratio managed | compression native | compression managed | × | decompression native | decompression managed | × |
|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| 1 | 9.886 | 9.886 | 1095 | 1432 | 1.31× (1.31–1.31) | 4193 | 3391 | 0.81× (0.81–0.81) |
| 3 | 9.922 | 9.922 | 1019 | 1301 | 1.27× (1.27–1.28) | 4308 | 3669 | 0.85× (0.84–0.85) |
| 5 | 10.527 | 10.527 | 361 | 360 | 1.00× (0.99–1.00) | 4493 | 3923 | 0.87× (0.87–0.87) |
| 7 | 10.524 | 10.524 | 189 | 186 | 0.99× (0.97–1.01) | 3695 | 3290 | 0.88× (0.88–0.88) |
| 9 | 10.344 | 10.344 | 119 | 122 | 1.03× (1.02–1.03) | 3560 | 3212 | 0.90× (0.89–0.90) |
| 13 | 10.225 | 10.225 | 74.2 | 84.5 | 1.14× (1.13–1.14) | 3788 | 3344 | 0.88× (0.87–0.88) |
| 16 | 10.764 | 10.764 | 6.78 | 7.39 | 1.09× (1.09–1.09) | 4993 | 3923 | 0.79× (0.78–0.79) |
| 19 | 10.760 | 10.760 | 6.80 | 7.43 | 1.09× (1.09–1.10) | 4874 | 3980 | 0.81× (0.81–0.82) |

### lz4, silesia

| level | ratio native | ratio managed | compression native | compression managed | × | decompression native | decompression managed | × |
|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| 1 | 2.113 | 2.113 | 1029 | 947 | 0.92× (0.92–0.92) | 6658 | 6486 | 0.97× (0.97–0.97) |
| 2 | 2.399 | 2.399 | 432 | 407 | 0.95× (0.94–0.95) | 5778 | 5654 | 0.98× (0.98–0.98) |
| 3 | 2.606 | 2.606 | 148 | 147 | 0.99× (0.99–1.00) | 6050 | 5834 | 0.96× (0.96–0.97) |
| 6 | 2.704 | 2.704 | 84.8 | 83.6 | 0.99× (0.99–0.99) | 6311 | 6072 | 0.96× (0.96–0.96) |
| 9 | 2.721 | 2.721 | 44.9 | 43.1 | 0.96× (0.88–1.05; 6) | 6385 | 6132 | 0.96× (0.96–0.96) |
| 12 | 2.743 | 2.743 | 17.1 | 15.6 | 0.94× (0.91–1.05; 6) | 6652 | 6357 | 0.95× (0.95–0.96) |

### lz4, silesia-64k

| level | ratio native | ratio managed | compression native | compression managed | × | decompression native | decompression managed | × |
|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| 1 | 2.084 | 2.084 | 908 | 879 | 0.97× (0.97–0.97) | 5248 | 5092 | 0.97× (0.97–0.97) |
| 2 | 2.266 | 2.266 | 353 | 333 | 0.94× (0.94–0.94) | 5653 | 5471 | 0.97× (0.97–0.97) |
| 3 | 2.409 | 2.409 | 164 | 160 | 0.97× (0.97–0.98) | 5973 | 5683 | 0.95× (0.95–0.95) |
| 6 | 2.467 | 2.467 | 107 | 104 | 0.97× (0.97–0.97) | 6169 | 5871 | 0.95× (0.95–0.96) |
| 9 | 2.476 | 2.476 | 62.4 | 61.0 | 0.97× (0.93–1.01; 4) | 6045 | 5784 | 0.96× (0.95–0.96) |
| 12 | 2.490 | 2.490 | 26.5 | 23.4 | 0.92× (0.90–0.94; 4) | 5648 | 5641 | 1.00× (1.00–1.01) |

### lz4, github

| level | ratio native | ratio managed | compression native | compression managed | × | decompression native | decompression managed | × |
|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| 1 | 2.296 | 2.296 | 1761 | 1997 | 1.14× (1.13–1.15; 6) | 9738 | 9831 | 1.01× (1.00–1.06; 6) |
| 2 | 2.345 | 2.345 | 1094 | 1079 | 0.96× (0.91–1.03; 6) | 9785 | 9624 | 0.99× (0.95–1.05; 6) |
| 3 | 2.364 | 2.364 | 540 | 524 | 0.96× (0.93–0.98; 6) | 10187 | 10086 | 0.99× (0.95–1.03; 6) |
| 6 | 2.364 | 2.364 | 536 | 518 | 0.96× (0.93–0.96; 6) | 10048 | 9926 | 0.99× (0.95–1.04; 6) |
| 9 | 2.364 | 2.364 | 537 | 436 | 0.82× (0.71–0.85; 6) | 10250 | 9975 | 0.99× (0.95–1.02; 6) |
| 12 | 2.364 | 2.364 | 176 | 138 | 0.78× (0.70–0.81; 6) | 9825 | 9730 | 0.99× (0.95–0.99; 6) |

### brotli, silesia

| level | ratio native | ratio managed | compression native | compression managed | × | decompression native | decompression managed | × |
|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| 1 | 2.884 | 2.884 | 386 | 393 | 0.99× (0.95–1.03; 4) | 547 | 691 | 1.24× (1.22–1.26; 4) |
| 4 | 3.304 | 3.304 | 116 | 115 | 0.93× (0.56–1.21; 4) | 602 | 712 | 1.21× (1.14–1.28; 4) |
| 5 | 3.558 | 3.558 | 49.8 | 56.5 | 1.15× (1.00–1.48; 4) | 675 | 736 | 1.11× (1.08–1.13; 4) |
| 9 | 3.738 | 3.738 | 11.0 | 13.9 | 1.13× (1.02–1.31; 4) | 637 | 743 | 1.14× (1.07–1.17; 4) |
| 11 | 4.197 | 4.197 | 0.82 | 0.99 | 1.23× (1.21–1.27) | 566 | 594 | 1.01× (0.97–1.09) |

### brotli, silesia-64k

| level | ratio native | ratio managed | compression native | compression managed | × | decompression native | decompression managed | × |
|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| 1 | 2.685 | 2.685 | 273 | 437 | 1.67× (0.99–1.70; 4) | 518 | 595 | 1.19× (1.16–1.22; 4) |
| 4 | 2.968 | 2.968 | 119 | 101 | 0.86× (0.82–0.90; 4) | 575 | 658 | 1.12× (0.90–1.17; 4) |
| 5 | 3.145 | 3.145 | 69.3 | 54.2 | 0.80× (0.72–0.82; 4) | 576 | 645 | 1.14× (1.07–1.20; 4) |
| 9 | 3.178 | 3.178 | 20.2 | 28.6 | 1.42× (1.25–1.89; 4) | 549 | 561 | 1.09× (1.07–1.14; 4) |
| 11 | 3.569 | 3.569 | 0.89 | 0.97 | 1.05× (1.04–1.20) | 445 | 443 | 1.02× (0.98–1.06) |

### brotli, silesia-sample

| level | ratio native | ratio managed | compression native | compression managed | × | decompression native | decompression managed | × |
|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| 0 | 2.249 | 2.249 | 499 | 501 | 0.97× (0.94–0.97; 3) | – | – | – |
| 1 | 2.442 | 2.442 | 390 | 408 | 1.04× (1.01–1.05; 3) | – | – | – |
| 2 | 2.602 | 2.602 | 176 | 169 | 0.96× (0.94–0.97; 3) | – | – | – |
| 3 | 2.622 | 2.622 | 127 | 114 | 0.93× (0.91–0.95; 3) | – | – | – |
| 4 | 2.660 | 2.660 | 74.7 | 83.7 | 0.94× (0.90–1.89; 3) | – | – | – |
| 5 | 2.884 | 2.884 | 45.5 | 39.6 | 1.14× (1.07–1.21; 3) | – | – | – |
| 6 | 2.910 | 2.910 | 28.5 | 30.3 | 1.08× (0.99–1.21; 3) | – | – | – |
| 7 | 2.926 | 2.926 | 18.8 | 20.8 | 1.07× (1.00–1.11; 3) | – | – | – |
| 8 | 2.936 | 2.936 | 9.92 | 16.4 | 1.40× (1.02–1.63; 3) | – | – | – |
| 9 | 2.945 | 2.945 | 7.95 | 8.54 | 1.12× (1.06–1.75; 3) | – | – | – |
| 10 | 3.206 | 3.206 | 1.67 | 1.60 | 1.10× (1.05–1.11; 3) | – | – | – |
| 11 | 3.312 | 3.312 | 0.78 | 0.87 | 1.08× (1.05–1.10; 3) | – | – | – |

### brotli, github

| level | ratio native | ratio managed | compression native | compression managed | × | decompression native | decompression managed | × |
|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| 0 | 2.426 | 2.426 | 290 | 314 | 1.08× (1.08–1.09; 3) | – | – | – |
| 1 | 2.781 | 2.781 | 185 | 193 | 1.03× (0.95–1.04; 10) | 446 | 415 | 0.94× (0.91–1.01; 7) |
| 2 | 2.856 | 2.856 | 210 | 213 | 1.02× (1.02–1.05; 3) | – | – | – |
| 3 | 3.071 | 3.071 | 94.9 | 101 | 1.06× (1.06–1.07; 3) | – | – | – |
| 4 | 3.047 | 3.047 | 64.9 | 54.7 | 0.85× (0.58–0.87; 10) | 473 | 442 | 0.94× (0.92–1.07; 7) |
| 5 | 3.309 | 3.309 | 61.8 | 51.0 | 0.83× (0.80–0.85; 10) | 490 | 447 | 0.92× (0.89–0.97; 7) |
| 6 | 3.309 | 3.309 | 59.7 | 47.8 | 0.82× (0.80–0.83; 3) | – | – | – |
| 7 | 3.319 | 3.319 | 47.6 | 39.2 | 0.81× (0.78–0.85; 3) | – | – | – |
| 8 | 3.319 | 3.319 | 54.4 | 45.2 | 0.81× (0.79–0.83; 3) | – | – | – |
| 9 | 3.331 | 3.331 | 1.00 | 39.2 | 37.95× (32.67–44.72; 10) | 470 | 428 | 0.91× (0.90–0.92; 7) |
| 10 | 3.327 | 3.327 | 1.74 | 1.69 | 0.98× (0.97–1.04; 3) | – | – | – |
| 11 | 3.466 | 3.466 | 0.96 | 0.94 | 1.01× (0.89–1.04; 10) | 336 | 319 | 0.95× (0.92–0.97; 7) |

### xz, silesia

| level | ratio native | ratio managed | compression native | compression managed | × | decompression native | decompression managed | × |
|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| 0 | 3.386 | 3.386 | 34.1 | 47.9 | 1.42× (1.26–1.47) | 173 | 116 | 0.67× (0.67–0.68) |
| 1 | 3.628 | 3.628 | 32.2 | 40.5 | 1.25× (1.24–1.29) | 197 | 130 | 0.66× (0.65–0.66) |
| 3 | 3.801 | 3.801 | 13.9 | 14.4 | 1.08× (0.97–1.12) | 205 | 135 | 0.66× (0.65–0.66) |
| 6 | 4.306 | 4.306 | 4.91 | 4.95 | 1.01× (1.01–1.01) | 206 | 137 | 0.66× (0.66–0.67) |
| 9 | 4.347 | 4.347 | 4.59 | 4.61 | 1.01× (0.95–1.10) | 212 | 145 | 0.67× (0.67–0.69) |

### xz, silesia-64k

| level | ratio native | ratio managed | compression native | compression managed | × | decompression native | decompression managed | × |
|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| 0 | 3.152 | 3.152 | 35.9 | 51.4 | 1.44× (1.33–1.49) | 157 | 106 | 0.67× (0.67–0.67) |
| 1 | 3.250 | 3.250 | 37.0 | 44.1 | 1.19× (1.19–1.20) | 166 | 111 | 0.67× (0.67–0.67) |
| 3 | 3.288 | 3.288 | 31.2 | 37.7 | 1.21× (1.21–1.21) | 168 | 113 | 0.67× (0.67–0.70) |
| 6 | 3.493 | 3.493 | 9.20 | 9.43 | 1.03× (1.01–1.07) | 166 | 107 | 0.66× (0.64–0.67) |
| 9 | 3.493 | 3.493 | 6.72 | 9.44 | 1.35× (1.35–1.44) | 155 | 111 | 0.71× (0.71–0.71) |

### xz, github

| level | ratio native | ratio managed | compression native | compression managed | × | decompression native | decompression managed | × |
|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| 0 | 2.379 | 2.379 | 40.8 | 68.8 | 1.68× (1.67–1.68) | 152 | 120 | 0.78× (0.77–0.79) |
| 1 | 2.386 | 2.386 | 19.6 | 45.8 | 2.38× (2.31–2.45) | 148 | 115 | 0.77× (0.77–0.78) |
| 3 | 2.386 | 2.386 | 9.84 | 56.2 | 5.78× (5.67–5.85) | 155 | 122 | 0.78× (0.77–0.80) |
| 6 | 2.406 | 2.406 | 3.89 | 15.1 | 3.85× (3.81–3.89) | 157 | 124 | 0.79× (0.77–0.80) |
| 9 | 2.406 | 2.406 | 0.44 | 9.67 | 22.41× (20.45–23.02) | 78.1 | 123 | 1.59× (1.59–1.60) |

### zlib, silesia

| level | ratio native | ratio managed | compression native | compression managed | × | decompression native | decompression managed | × |
|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| 1 | 2.252 | 2.658 | 366 | 270 | 0.74× (0.74–0.74) | 1041 | 1146 | 1.09× (1.06–1.12) |
| 2 | 2.815 | 2.854 | 190 | 167 | 0.87× (0.84–0.88) | 1060 | 1257 | 1.18× (1.18–1.19) |
| 4 | 3.014 | 3.017 | 133 | 119 | 0.89× (0.82–0.89) | 1052 | 1255 | 1.19× (1.18–1.19) |
| 6 | 3.075 | 3.082 | 111 | 103 | 0.93× (0.92–0.93) | 1174 | 1381 | 1.18× (1.18–1.18) |
| 9 | 3.136 | 3.131 | 43.1 | 39.6 | 0.91× (0.89–0.93) | 1195 | 1395 | 1.18× (1.17–1.18) |

### zlib, silesia-64k

| level | ratio native | ratio managed | compression native | compression managed | × | decompression native | decompression managed | × |
|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| 1 | 2.202 | 2.604 | 424 | 306 | 0.72× (0.72–0.73) | 1006 | 1163 | 1.16× (1.15–1.16) |
| 2 | 2.740 | 2.772 | 225 | 204 | 0.90× (0.90–0.91) | 997 | 1165 | 1.17× (1.17–1.17) |
| 4 | 2.902 | 2.910 | 160 | 135 | 0.85× (0.84–0.89) | 1042 | 1208 | 1.16× (1.13–1.23) |
| 6 | 2.953 | 2.970 | 119 | 106 | 0.89× (0.88–0.89) | 1085 | 1269 | 1.17× (1.16–1.17) |
| 9 | 3.008 | 3.006 | 50.4 | 45.8 | 0.91× (0.90–0.91) | 1112 | 1293 | 1.16× (1.16–1.16) |

### zlib, github

| level | ratio native | ratio managed | compression native | compression managed | × | decompression native | decompression managed | × |
|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| 1 | 2.488 | 3.022 | 327 | 271 | 0.83× (0.83–0.83) | 1029 | 1388 | 1.35× (1.34–1.35) |
| 2 | 3.097 | 3.125 | 127 | 227 | 1.79× (1.77–1.82) | 470 | 671 | 1.43× (1.42–1.43) |
| 4 | 3.131 | 3.135 | 116 | 208 | 1.79× (1.77–1.80) | 472 | 672 | 1.42× (1.42–1.43) |
| 6 | 3.154 | 3.154 | 111 | 163 | 1.46× (1.46–1.48) | 438 | 624 | 1.43× (1.42–1.43) |
| 9 | 3.179 | 3.179 | 79.8 | 134 | 1.70× (1.67–1.72) | 322 | 472 | 1.44× (1.43–1.46) |
