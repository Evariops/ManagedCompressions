# XZ level by level, AMD Ryzen 9 7950X (x64), JIT

`bench/ManagedCompressions.Bench`: liblzma 5.8.4, built with MSVC from xz-utils' sources by
`tools/native-ref/build-xz.sh` (the tests' oracle), through its buffer calls (`lzma_easy_buffer_encode` with
a CRC64 check, `lzma_stream_buffer_decode`), each building and freeing its coder, against an `XzCompressor`
and an `XzDecompressor` kept from record to record. Timed in alternating rounds on one thread, in MB/s of
uncompressed data, each figure the median of its rounds. × is the managed speedup over the native one,
taken round by round, with its 95% interval; an interval covers its own process only.

The machine is an AMD Ryzen 9 7950X (Zen 4, x86-64 with AVX-512) under Windows 11 (build 26300), .NET
11.0.0. The process runs at a high priority, its timed thread kept on logical processor 2.

```sh
tools/native-ref/build-xz.sh
dotnet run -c Release -f net11.0 --project bench/ManagedCompressions.Bench -- --codecs xz --seconds 3 --core 2
```

The presets are xz's: 0 to 3 in LZMA's fast mode, 6 its default, 9 with a 64 MiB dictionary. On the JSON
records, liblzma's buffer calls build their coder and its dictionary for each record of 800 bytes, which the
managed side keeps: that, not the coding, is what the speedups there measure.

### xz, silesia

| level | ratio native | ratio managed | compression native | compression managed | × | decompression native | decompression managed | × |
|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| 0 | 3.386 | 3.386 | 40.2 | 40.7 | 1.01× (1.01–1.01) | 121 | 110 | 0.90× (0.90–0.92) |
| 1 | 3.628 | 3.628 | 33.6 | 33.4 | 0.99× (0.99–1.01) | 136 | 126 | 0.92× (0.92–0.93) |
| 3 | 3.801 | 3.801 | 12.8 | 13.4 | 1.04× (1.03–1.05) | 147 | 133 | 0.91× (0.90–0.93) |
| 6 | 4.306 | 4.306 | 4.67 | 4.59 | 0.98× (0.98–0.99) | 155 | 143 | 0.92× (0.89–0.92) |
| 9 | 4.347 | 4.347 | 4.03 | 3.92 | 0.97× (0.97–0.98) | 154 | 142 | 0.93× (0.91–0.94) |

### xz, silesia-64k

| level | ratio native | ratio managed | compression native | compression managed | × | decompression native | decompression managed | × |
|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| 0 | 3.152 | 3.152 | 37.8 | 40.7 | 1.08× (1.07–1.08) | 109 | 101 | 0.92× (0.91–0.93) |
| 1 | 3.250 | 3.250 | 23.5 | 39.2 | 1.67× (1.66–1.67) | 110 | 104 | 0.96× (0.94–0.96) |
| 3 | 3.288 | 3.288 | 15.0 | 32.3 | 2.15× (2.14–2.16) | 111 | 107 | 0.97× (0.96–0.97) |
| 6 | 3.493 | 3.493 | 6.23 | 8.39 | 1.36× (1.35–1.36) | 110 | 105 | 0.95× (0.95–0.96) |
| 9 | 3.493 | 3.493 | 4.72 | 8.13 | 1.73× (1.72–1.73) | 110 | 105 | 0.96× (0.96–0.98) |

### xz, github

| level | ratio native | ratio managed | compression native | compression managed | × | decompression native | decompression managed | × |
|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| 0 | 2.379 | 2.379 | 26.6 | 56.5 | 2.14× (2.12–2.16) | 131 | 113 | 0.86× (0.83–0.88) |
| 1 | 2.386 | 2.386 | 2.89 | 52.9 | 18.63× (18.39–19.15) | 60.0 | 113 | 1.91× (1.91–1.92) |
| 3 | 2.386 | 2.386 | 2.37 | 50.7 | 21.61× (20.96–21.80) | 41.8 | 113 | 2.73× (2.71–2.75) |
| 6 | 2.406 | 2.406 | 1.84 | 13.0 | 6.89× (6.74–7.28) | 42.3 | 114 | 2.73× (2.71–2.75) |
| 9 | 2.406 | 2.406 | 1.37 | 9.29 | 6.79× (6.73–7.22) | 41.5 | 114 | 2.79× (2.77–2.81) |

Throughputs in MB/s of uncompressed data (10^6 bytes a second), median of the rounds; a crowd's (a set named `x N`) are N threads' together. × is the managed speedup over the native one, paired round by round, with its 95% interval where measured. Decompression decodes the native side's output at each level. ≠ marks an output that differs from the native one where it should not, or that does not read back.
