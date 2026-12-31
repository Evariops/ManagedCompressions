# .NET 10 beside .NET 11, Apple M4 Pro (arm64)

The level-by-level benchmark at levels 1, 3 and 9, once on .NET 10.0.16 and once on .NET 11.0.1, one after
the other on 2026-12-30, under macOS 27.3.1, at 3ee6544 (0.6.0's code):

```sh
dotnet run -c Release -f net10.0 --project bench/ManagedCompressions.Bench -- --codecs zstd,lz4 --levels 1,3,9 --seconds 2 --results levels-net10.tsv
dotnet run -c Release -f net11.0 --project bench/ManagedCompressions.Bench -- --codecs zstd,lz4 --levels 1,3,9 --seconds 2 --results levels-net11.tsv
```

The native side, NativeCompressions.Zstandard 1.3.5 and NativeCompressions.LZ4 1.3.5, is the same code on
both runtimes: each managed speed is read against it round by round, in rounds that alternate with it, so
the comparison survives the machine's drift between the two runs. The last column is .NET 10's ratio over
.NET 11's: below 1.000, .NET 10 is slower.

| codec | workload | level | direction | .NET 10, managed/native | .NET 11, managed/native | .NET 10 / .NET 11 |
|:--|:--|--:|:--|--:|--:|--:|
| zstd | silesia | 1 | compression | 1.00× | 1.00× | 0.993 |
| zstd | silesia | 1 | decompression | 1.17× | 1.17× | 0.998 |
| zstd | silesia | 3 | compression | 1.01× | 1.03× | 0.984 |
| zstd | silesia | 3 | decompression | 1.29× | 1.31× | 0.985 |
| zstd | silesia | 9 | compression | 0.96× | 0.96× | 1.000 |
| zstd | silesia | 9 | decompression | 1.28× | 1.29× | 0.992 |
| zstd | silesia-64k | 1 | compression | 1.01× | 1.02× | 0.983 |
| zstd | silesia-64k | 1 | decompression | 1.19× | 1.19× | 0.998 |
| zstd | silesia-64k | 3 | compression | 0.99× | 1.00× | 0.990 |
| zstd | silesia-64k | 3 | decompression | 1.24× | 1.25× | 0.994 |
| zstd | silesia-64k | 9 | compression | 0.93× | 0.94× | 0.989 |
| zstd | silesia-64k | 9 | decompression | 1.28× | 1.29× | 0.991 |
| zstd | github | 1 | compression | 1.26× | 1.29× | 0.981 |
| zstd | github | 1 | decompression | 1.40× | 1.43× | 0.978 |
| zstd | github | 3 | compression | 1.15× | 1.17× | 0.982 |
| zstd | github | 3 | decompression | 1.44× | 1.44× | 0.996 |
| zstd | github | 9 | compression | 1.14× | 1.14× | 1.005 |
| zstd | github | 9 | decompression | 1.44× | 1.45× | 0.991 |
| zstd | github-dict | 1 | compression | 1.28× | 1.31× | 0.979 |
| zstd | github-dict | 1 | decompression | 1.27× | 1.38× | 0.926 |
| zstd | github-dict | 3 | compression | 1.29× | 1.32× | 0.981 |
| zstd | github-dict | 3 | decompression | 1.32× | 1.39× | 0.956 |
| zstd | github-dict | 9 | compression | 1.38× | 1.38× | 0.999 |
| zstd | github-dict | 9 | decompression | 1.31× | 1.33× | 0.985 |
| lz4 | silesia | 1 | compression | 1.06× | 1.06× | 0.998 |
| lz4 | silesia | 1 | decompression | 1.14× | 1.15× | 0.998 |
| lz4 | silesia | 3 | compression | 1.13× | 1.13× | 0.999 |
| lz4 | silesia | 3 | decompression | 1.16× | 1.16× | 1.002 |
| lz4 | silesia | 9 | compression | 1.11× | 1.11× | 0.998 |
| lz4 | silesia | 9 | decompression | 1.15× | 1.15× | 1.000 |
| lz4 | silesia-64k | 1 | compression | 1.00× | 1.01× | 0.994 |
| lz4 | silesia-64k | 1 | decompression | 1.13× | 1.13× | 0.999 |
| lz4 | silesia-64k | 3 | compression | 1.09× | 1.09× | 1.005 |
| lz4 | silesia-64k | 3 | decompression | 1.13× | 1.13× | 1.002 |
| lz4 | silesia-64k | 9 | compression | 1.13× | 1.12× | 1.005 |
| lz4 | silesia-64k | 9 | decompression | 1.13× | 1.13× | 1.001 |
| lz4 | github | 1 | compression | 1.34× | 1.36× | 0.986 |
| lz4 | github | 1 | decompression | 1.43× | 1.47× | 0.976 |
| lz4 | github | 3 | compression | 0.95× | 0.96× | 0.991 |
| lz4 | github | 3 | decompression | 1.45× | 1.49× | 0.972 |
| lz4 | github | 9 | compression | 0.96× | 0.96× | 0.994 |
| lz4 | github | 9 | decompression | 1.47× | 1.49× | 0.985 |

Geometric means of the last column: 0.989 for Zstandard compression, 0.982 for its decompression, 0.997 for
LZ4 compression and 0.993 for LZ4 decompression; 0.989 over every case. One case runs more than 5 % slower
on .NET 10, by 7 %: Zstandard's decompression of the JSON records with their dictionary at level 1. That
workload moves as much from one process to the next on .NET 11 alone: 1.39 to 1.49× at that level in the
[level-by-level results](../levels.md)' three processes, 1.38× here. Every output read back on both runtimes, and
matched the native one but for LZ4's level 9, for the reason those results give.
