# Level by level, AMD Ryzen 9 7950X (x64), JIT

`bench/ManagedCompressions.Bench`: NativeCompressions.Zstandard 1.3.0 (zstd 1.5.7) and NativeCompressions.LZ4
1.3.4 (lz4 1.11.1; LZ4's tables measured again on 2026-12-01, see below) against the managed codecs, timed in alternating rounds on one thread, in MB/s of
uncompressed data, each figure the median of its rounds. × is the managed speedup over the native one,
taken round by round, with its 95% interval; an interval covers its own process only (see below).

The machine is an AMD Ryzen 9 7950X (Zen 4, x86-64 with AVX-512) under Windows 11 (build 26300), .NET
11.0.0. The process runs at a high priority, its timed thread kept on logical processor 2.
NativeCompressions' win-x64 libraries are built with GCC 16.2 (MSYS2), the same files as in its 1.1.0: its
libzstd has zstd's assembly Huffman decoder and its BMI2 code, which the arm64 build has no counterpart of.

```sh
dotnet run -c Release -f net11.0 --project bench/ManagedCompressions.Bench -- --codecs zstd,lz4 --seconds 3 --core 2
```

BenchmarkDotNet ran at the same time on the processor's other eight cores, the other CCD with its own L3
cache, as for the previous results. The native speeds came out at 0.97 to 1.12 times those of the previous
run, 1.001 on average.

The code is compiled anew in each process, and where it lands moves a few cases by several percent from
process to process. Two cases of that run came out unlike every other process that measured them: zstd's
compression of the JSON records at levels 1 and 3 (1.22× and 1.02×, against 1.28× to 1.32× and 1.15× to
1.23× in three more processes of the JSON records, and no change at all in an A/B of six pairs of processes
against the previous results' commit). The rows of zstd's JSON records, with and without the dictionary,
are the median of those three processes.

### LZ4, measured again on 2026-12-01

LZ4's tables were measured again at `main`'s d9fe30a, against NativeCompressions.LZ4 1.3.4, which ships
lz4 1.11.1, the version the compressors write the bytes of:

```sh
dotnet run -c Release -f net11.0 --project bench/ManagedCompressions.Bench -- --codecs lz4 --seconds 3 --core 2
```

lz4's high-compression levels now run on a state kept from block to block, `LZ4_resetStreamHC_fast` then
`LZ4_compress_HC_continue` (what `LZ4_compress_HC_extStateHC_fastReset` does, which NativeCompressions'
library does not export), as the managed compressor keeps its tables. The earlier tables compared them with
`LZ4_compress_HC_extStateHC`, which clears 256 KiB of tables before every block: on the JSON records, that
clearing was most of what they measured (3.42× at level 2, 1.73× at level 9). The fast levels still go
through `LZ4_compress_fast_extState`, which clears 16 KiB as `LZ4_compress_default` does: lz4's fast-reset
variant writes other bytes on small blocks.

No other benchmark ran meanwhile, but a few threads of other programs did, about four logical processors
of thirty-two. silesia.tar whole and its 64 KiB pages come from one process, the JSON records from three
more, each row the median of the three. Level 9 of the JSON records depends on the process: 0.88× to 0.92×
in those three, 0.59× to 0.73× in three others, the code the JIT makes of the hash chains differing from
one process to the next (it is compiled with a synthesized profile); compiled at once, without tiers, it
ran at 0.64× in five processes out of five. The pages decoded at 0.95× to 0.98× in this run, where earlier
runs saw 0.86× to 1.01× depending on the process.

### zstd, silesia

| level | ratio native | ratio managed | compression native | compression managed | × | decompression native | decompression managed | × |
|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| 1 | 2.896 | 2.896 | 710 | 721 | 1.02× (1.01–1.02) | 2166 | 2196 | 1.01× (1.01–1.02) |
| 3 | 3.205 | 3.205 | 445 | 431 | 0.97× (0.97–0.97) | 1883 | 2042 | 1.08× (1.08–1.09) |
| 5 | 3.378 | 3.378 | 222 | 219 | 0.99× (0.99–1.00) | 1851 | 2037 | 1.10× (1.10–1.10) |
| 7 | 3.518 | 3.518 | 145 | 146 | 1.01× (1.00–1.02) | 1997 | 2189 | 1.10× (1.10–1.10) |
| 9 | 3.588 | 3.588 | 113 | 113 | 1.00× (0.99–1.01) | 2041 | 2213 | 1.09× (1.08–1.09) |
| 13 | 3.674 | 3.674 | 27.1 | 27.4 | 1.01× (1.00–1.02) | 2108 | 2284 | 1.08× (1.08–1.09) |
| 16 | 3.834 | 3.834 | 11.8 | 12.0 | 1.02× (1.02–1.02) | 2033 | 2199 | 1.08× (1.08–1.08) |
| 19 | 4.011 | 4.011 | 5.21 | 5.61 | 1.07× (1.04–1.08) | 1879 | 2047 | 1.09× (1.09–1.09) |

### zstd, silesia-64k

| level | ratio native | ratio managed | compression native | compression managed | × | decompression native | decompression managed | × |
|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| 1 | 2.763 | 2.763 | 686 | 695 | 1.01× (1.01–1.01) | 1948 | 1970 | 1.01× (1.01–1.01) |
| 3 | 2.882 | 2.882 | 519 | 500 | 0.96× (0.96–0.96) | 1832 | 1919 | 1.05× (1.05–1.05) |
| 5 | 2.980 | 2.980 | 210 | 203 | 0.97× (0.97–0.97) | 1626 | 1758 | 1.08× (1.08–1.08) |
| 7 | 3.056 | 3.056 | 131 | 129 | 0.98× (0.98–0.98) | 1777 | 1874 | 1.05× (1.05–1.06) |
| 9 | 3.078 | 3.078 | 101 | 101 | 1.00× (1.00–1.00) | 1818 | 1935 | 1.06× (1.06–1.07) |
| 13 | 3.099 | 3.099 | 31.1 | 31.3 | 1.01× (1.01–1.01) | 1742 | 1822 | 1.05× (1.05–1.05) |
| 16 | 3.244 | 3.244 | 12.4 | 13.6 | 1.10× (1.10–1.10) | 1537 | 1649 | 1.07× (1.07–1.07) |
| 19 | 3.258 | 3.258 | 6.02 | 6.62 | 1.10× (1.10–1.10) | 1525 | 1619 | 1.06× (1.06–1.06) |

### zstd, github

| level | ratio native | ratio managed | compression native | compression managed | × | decompression native | decompression managed | × |
|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| 1 | 2.866 | 2.866 | 335 | 442 | 1.32× (1.32–1.32) | 928 | 1103 | 1.19× (1.19–1.19) |
| 3 | 2.992 | 2.992 | 306 | 358 | 1.17× (1.17–1.17) | 666 | 750 | 1.13× (1.13–1.13) |
| 5 | 3.019 | 3.019 | 187 | 200 | 1.07× (1.07–1.08) | 674 | 760 | 1.13× (1.13–1.13) |
| 7 | 3.019 | 3.019 | 175 | 188 | 1.07× (1.07–1.08) | 670 | 757 | 1.13× (1.13–1.13) |
| 9 | 3.019 | 3.019 | 130 | 154 | 1.17× (1.17–1.18) | 672 | 756 | 1.13× (1.12–1.13) |
| 13 | 3.070 | 3.070 | 38.8 | 42.9 | 1.11× (1.10–1.11) | 682 | 781 | 1.15× (1.15–1.15) |
| 16 | 3.063 | 3.063 | 11.7 | 13.1 | 1.12× (1.12–1.12) | 682 | 778 | 1.14× (1.14–1.14) |
| 19 | 3.070 | 3.070 | 9.09 | 10.2 | 1.12× (1.12–1.12) | 683 | 784 | 1.15× (1.15–1.15) |

### zstd, github-dict

| level | ratio native | ratio managed | compression native | compression managed | × | decompression native | decompression managed | × |
|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| 1 | 9.886 | 9.886 | 1006 | 1445 | 1.44× (1.43–1.44) | 3084 | 3563 | 1.15× (1.15–1.15) |
| 3 | 9.922 | 9.922 | 943 | 1362 | 1.45× (1.44–1.45) | 3202 | 3607 | 1.12× (1.12–1.12) |
| 5 | 10.527 | 10.527 | 367 | 363 | 0.99× (0.99–0.99) | 3397 | 4067 | 1.20× (1.20–1.20) |
| 7 | 10.524 | 10.524 | 192 | 191 | 0.99× (0.98–1.01) | 2941 | 3355 | 1.14× (1.14–1.15) |
| 9 | 10.344 | 10.344 | 119 | 121 | 1.02× (1.01–1.02) | 2841 | 3293 | 1.16× (1.16–1.16) |
| 13 | 10.225 | 10.225 | 69.0 | 84.3 | 1.22× (1.22–1.23) | 2980 | 3405 | 1.14× (1.14–1.14) |
| 16 | 10.764 | 10.764 | 6.65 | 7.59 | 1.15× (1.14–1.15) | 3502 | 4142 | 1.18× (1.17–1.18) |
| 19 | 10.760 | 10.760 | 6.64 | 7.61 | 1.15× (1.14–1.15) | 3487 | 4180 | 1.20× (1.20–1.20) |

### lz4, silesia

| level | ratio native | ratio managed | compression native | compression managed | × | decompression native | decompression managed | × |
|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| 1 | 2.113 | 2.113 | 1035 | 938 | 0.91× (0.91–0.91) | 6517 | 6360 | 0.98× (0.98–0.98) |
| 2 | 2.399 | 2.399 | 458 | 420 | 0.91× (0.90–0.92) | 5633 | 5521 | 0.98× (0.98–0.98) |
| 3 | 2.606 | 2.606 | 151 | 149 | 0.99× (0.99–0.99) | 5916 | 5725 | 0.97× (0.97–0.97) |
| 6 | 2.704 | 2.704 | 86.3 | 84.1 | 0.97× (0.96–0.98) | 6165 | 5930 | 0.96× (0.96–0.97) |
| 9 | 2.721 | 2.721 | 52.6 | 51.4 | 0.98× (0.98–0.98) | 6233 | 6007 | 0.96× (0.96–0.96) |
| 12 | 2.743 | 2.743 | 19.3 | 18.8 | 0.97× (0.97–0.98) | 6568 | 6303 | 0.96× (0.96–0.96) |

### lz4, silesia-64k

| level | ratio native | ratio managed | compression native | compression managed | × | decompression native | decompression managed | × |
|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| 1 | 2.084 | 2.084 | 936 | 881 | 0.94× (0.94–0.94) | 5284 | 5178 | 0.98× (0.98–0.98) |
| 2 | 2.266 | 2.266 | 370 | 343 | 0.93× (0.92–0.93) | 5754 | 5643 | 0.98× (0.98–0.98) |
| 3 | 2.409 | 2.409 | 168 | 166 | 0.99× (0.99–1.00) | 5969 | 5718 | 0.96× (0.95–0.96) |
| 6 | 2.467 | 2.467 | 108 | 106 | 0.98× (0.96–0.98) | 6148 | 5931 | 0.96× (0.96–0.97) |
| 9 | 2.476 | 2.476 | 74.7 | 71.0 | 0.95× (0.94–0.95) | 6220 | 5900 | 0.95× (0.95–0.95) |
| 12 | 2.490 | 2.490 | 27.7 | 26.6 | 0.96× (0.96–0.96) | 6460 | 6118 | 0.95× (0.95–0.95) |

### lz4, github

| level | ratio native | ratio managed | compression native | compression managed | × | decompression native | decompression managed | × |
|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| 1 | 2.296 | 2.296 | 1740 | 2039 | 1.17× (1.17–1.17) | 10098 | 10328 | 1.02× (1.02–1.02) |
| 2 | 2.345 | 2.345 | 1226 | 1138 | 0.93× (0.93–0.93) | 10024 | 10461 | 1.05× (1.04–1.05) |
| 3 | 2.364 | 2.364 | 560 | 530 | 0.94× (0.94–0.95) | 10123 | 10569 | 1.04× (1.04–1.04) |
| 6 | 2.364 | 2.364 | 550 | 537 | 0.98× (0.97–0.98) | 10515 | 10487 | 1.00× (1.00–1.00) |
| 9 | 2.364 | 2.364 | 552 | 488 | 0.89× (0.88–0.89) | 10487 | 10461 | 0.99× (0.99–0.99) |
| 12 | 2.364 | 2.364 | 153 | 136 | 0.89× (0.89–0.89) | 10123 | 10596 | 1.05× (1.05–1.05) |

Throughputs in MB/s of uncompressed data (10^6 bytes a second), median of the rounds; a crowd's (a set named `x N`) are N threads' together. × is the managed speedup over the native one, paired round by round, with its 95% interval where measured. Decompression decodes the native side's output at each level. ≠ marks an output that differs from the native one where it should not, or that does not read back.
