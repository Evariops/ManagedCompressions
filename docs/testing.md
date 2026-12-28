# How it is tested

Two promises need checking. The compressors must write the same bytes as the native libraries, and the
decoders must accept and refuse the same inputs. And because the hot loops run without bounds checks,
something else has to prove they stay inside their buffers.

## Against the native libraries

The tests check the compressors against the native libraries byte for byte, at every level. They check
the decoders against every frame and block the native libraries write, against zstd's golden files and
its decodecorpus frames, and against the test files of brotli and xz-utils.

The native side is the upstream C code. libzstd 1.6.0 comes from NativeCompressions, the binding the
benchmarks also use. The scripts in `tools/native-ref` build the rest from source: libzstd with threads
for parallel compression, lz4 1.12.0 with lz4frame, brotli 1.1.1 with its whole API, and liblzma 5.8.5.
For zlib, the reference is zlib-ng as .NET ships it.

## Unsafe code, and what keeps it honest

The codecs' hot loops read and write through pointers and `Unsafe`, without the bounds checks of spans.
That choice is measured: on x64, ports of the LZ4 and Zstandard decoders to safe code ran at 74 to 87 %
of the speed under the JIT, and the Zstandard one at half of it under Native AOT.

In exchange, the code states the bounds it relies on, as Microsoft's
[unsafe code best practices](https://learn.microsoft.com/dotnet/standard/unsafe-code/best-practices)
recommend. The decoders, which read untrusted input, state the bounds of every access they make without
a check. The compressors state the bounds of their writes, to the destination and to their own buffers,
and of what they read back from those buffers. The Debug build asserts these bounds. The Release build
drops the assertions along with their arguments, so its machine code is the same as without them
([`src/Shared/Bounds.cs`](../src/Shared/Bounds.cs)).

## What runs on every pull request

| Check | What it catches |
|:--|:--|
| The test suite, on x64 and arm64 | differences from the native libraries, on both architectures |
| The test suite on Windows x64 and macOS arm64, on .NET 11 | what depends on the operating system: its C library, whose logarithms decide Brotli's bytes at qualities 10 and 11, and its guard pages |
| The test suite with AVX-512, AVX2 or all hardware intrinsics turned off, and without intrinsics on arm64 | bugs in the fallback paths a given processor would take |
| The test suite with 256-bit vectors preferred (`DOTNET_PreferredVectorBitWidth=256`) | a path that takes 512-bit vectors where the processor has AVX-512 but the runtime does not accelerate them, as it leaves them on some processors |
| The test suite in Debug | any access past the bounds an assertion states |
| The test suite under the GC's heap verification (`DOTNET_HeapVerify`) | a write past an array that damages the heap, whether an assertion covers it or not |
| Guard pages, in the tests and the fuzzers on Linux and macOS, and on Windows for Zstandard | a single byte read or written past either end of a source or destination, which faults |
| Fuzzing, two minutes per target | crashes, hangs, and any difference from the native libraries ([details](../fuzz/README.md)) |
| A Native AOT application, on linux-x64 and linux-arm64, .NET 10 and 11 | what trimming and ahead-of-time compilation refuse and the JIT tolerates |
| The packages | a missing README, NOTICE, LICENSE or symbol package |

A change to the documentation alone, Markdown files added or modified (`tools/docs-only.sh`), runs the hooks
and none of these, on a pull request or on `main`. A release runs them all.

Each night, the fuzzers also run for 50 minutes per target on the Debug build, with its bounds
assertions, optimized like the Release build. A night that ran no input of its own is red too.

Each week, the large tests below run on both runtimes.

A release is not published unless the last night and the last large tests are green and ran the code
released, or their failures are explained ([CONTRIBUTING](../CONTRIBUTING.md#releases)).

Each day, `tools/upstream-check.sh` compares the versions the tests are built against with the releases
of zstd, brotli, lz4 and xz, and an issue is opened for each newer one: a bug fixed in the library a codec
reproduces is a bug to look for in the codec.

## Running the tests

See [CONTRIBUTING.md](../CONTRIBUTING.md#building-and-testing). Some tests need more memory or time than a
pull request has, and run only when `MANAGEDCOMPRESSIONS_LARGE_TESTS=1` is set, one at a time
(`--max-threads 1`) where memory is short:

| Test | Memory |
|:--|--:|
| LZ4 frames of 2 GiB compressed into destinations below their bound | about 6 GiB |
| LZ4 frames of linked blocks past 2 GiB, past the positions the high levels count, against lz4 | little, but a minute |
| Brotli streams of 5 GiB, past the positions the encoder counts on 32 bits, against brotli | little, but some minutes |
| The largest LZMA2 dictionary fed more input than it holds | about 12 GiB |
| An XZ stream of more than 4 GiB in one block, past the positions the match finders count on 32 bits | little, but some minutes |
| A Zstandard dictionary of 700 MiB, larger than libzstd's chunk, loaded at a high index | about 3 GiB |
| Zstandard's parallel compression with an overlap of 2 GiB, against libzstd with threads | about 4 GiB |
| zlib sources of the largest array, compressed in one call at levels 1, 2, 3, 6 and 9 | about 2 GiB |
| zlib stored blocks of more than 2 GiB, refused without a byte written past the destination | about 4 GiB |
