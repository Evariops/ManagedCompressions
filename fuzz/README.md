# Fuzzing

Coverage-guided fuzzing of the libraries, with [libFuzzer](https://llvm.org/docs/LibFuzzer.html) through
[SharpFuzz](https://github.com/Metalnem/sharpfuzz). libFuzzer generates the inputs. SharpFuzz instruments
the published libraries, so that each input reports the branches it took. A target checks what the
libraries do with the input against the native libraries: zstd 1.6.0, as NativeCompressions ships it; lz4
1.12.0 with lz4frame, built from its sources by `tools/native-ref/build-lz4.sh`; brotli 1.1.1, built from
its sources by `tools/native-ref/build-brotli.sh` as .NET builds the one it ships, with the error codes
.NET's own library does not export on Linux; liblzma 5.8.5, built from its sources by
`tools/native-ref/build-xz.sh`; and zlib-ng, as .NET ships it in System.IO.Compression.Native.

The sources and destinations lie against inaccessible pages on Linux and macOS, so a single byte read or
written past either end faults. A target fails an input by throwing, and libFuzzer keeps the input. A
fault or a hang (`-timeout`) fails it the same way. So does, in the Debug build, a failed bounds
assertion: each access the libraries make without a bounds check asserts its bounds there
([`src/Shared/Bounds.cs`](../src/Shared/Bounds.cs)): their own tables, and the regions of a buffer
an access may use, which the pages around the buffer cannot tell apart.

| Target | Input | Guarantee |
|:--|:--|:--|
| `zstd-decompress` | `[flags][frame]` | a status, nothing consumed or written unless decoded; libzstd one-shot's verdict and content, with its documented leniency, and the formats before v0.8 left out (see below); `DecompressPrefix` gives the start of libzstd's content; `DecompressAsync`, reading blocks ahead, `Decompress`'s verdict and content |
| `zstd-stream-decompress` | `[flags][seed][stream]` | `ZstdDecoder` handed the stream in pieces, into destinations, of the sizes the seed draws, the decoders reused after `Reset`: every call within its spans and making progress; the verdict and content of libzstd's streaming decoder handed the whole stream, with the exceptions below |
| `zstd-compress` | `[level][flags][content]` | libzstd's frame byte for byte, levels -7 to 22, with or without a checksum, a dictionary (its bytes, or prepared once and shared) or long distance matching; it decodes back; one flag byte in sixteen, the content repeated up to 1.2 MiB and cut into jobs: libzstd decodes the frame, the same on one thread and on three |
| `zstd-stream-compress` | `[level][flags][seed][content]` | `ZstdEncoder` and `ZSTD_compressStream2` given the same calls, which the seed draws (pieces, flushes, frames ended mid-way, destinations from nothing to a megabyte), in windows of 1 KiB to 128 KiB the input buffer wraps in, with or without a checksum, a dictionary or a pledged size: each call takes and writes libzstd's bytes, the encoders reused after `Reset`; the frames decode back |
| `lz4-decompress` | `[capacity, 3 bytes][block]` | lz4's content for every block lz4 decodes, but those with a zero offset; `Decompress` agrees with `TryDecompress` |
| `lz4-compress` | `[level][content]` | lz4's block byte for byte, levels -7 to 12, the compressors reused from input to input; it decodes back |
| `lz4-frame-compress` | `[level][flags][seed][content]` | `Lz4FrameCompressor` writes `LZ4F_compressFrame`'s frame, and a new `Lz4FrameEncoder` given the calls the seed draws (updates, flushes, destinations of 1 byte to 4 MiB) those of `LZ4F_compressBegin`, `Update`, `Flush` and `End`, levels -8 to 12, every block size, linked or independent, checksums, content size, autoFlush, favorDecSpeed, with or without a dictionary; both decode back; one seed in eight, the content repeated up to 1.2 MiB in independent blocks of 64 or 256 KB: the same frame on one thread and on three |
| `lz4-frame-decompress` | `[flags][stream]` | `Lz4FrameDecoder` handed the stream whole or in pieces of 1, 7 or 4099 bytes, into destinations of 8 MiB, 1 byte, 1000 or 70 000 bytes against either guard page, checksums verified or not, legacy frames read or not, the first frame or every frame by one decoder: every call within its spans; `LZ4F_decompress`'s verdict, content and error code for each frame read, given the rest of the stream, and where it ends, but for the two kinds of blocks the LZ4 decoder reads otherwise (below); given whole into 8 MiB, the same status, content and error on three threads |
| `brotli-decompress` | `[flags][stream]` | a status, nothing consumed or written unless decoded; brotli 1.1.1's verdict, content and error code given the whole stream, into 4 MiB, the content's size, one byte less or a few hundred bytes; into less room than the content, a refusal for want of room where brotli may find the stream invalid first |
| `brotli-compress` | `[quality][window and mode][flags][content]` | brotli 1.1.1's stream byte for byte, qualities 0 to 11, windows 10 to 24, the three modes, into the bound, the stream's size, one byte less or a few hundred bytes, refused where brotli refuses it, nothing consumed or written then; the compressors reused from input to input; it decodes back |
| `brotli-stream-compress` | `[quality][window][seed][content]` | `BrotliStreamEncoder` and .NET's `BrotliEncoder` given the same calls, which the seed draws (pieces, flushes, the final call, destinations from nothing to 64 KiB): each call takes and writes the same bytes, with the same status; the stream decodes back |
| `brotli-stream-decompress` | `[seed][stream]` | `BrotliStreamDecoder` given the stream in pieces of up to 64 KiB, into destinations of 0 bytes to 64 KiB, which the seed draws: the content and bytes consumed of the one-shot decoder for a stream it decodes, its error for one it refuses, more input asked for one it finds truncated |
| `xz-decompress` | `[flags][file]` | a status, nothing consumed or written unless decoded; the verdict and content of liblzma 5.8.5's `lzma_stream_decoder` with `LZMA_CONCATENATED`, given the whole file, checks verified or not; into the content's size, a byte less or a few kilobytes, the verdict of `lzma_stream_buffer_decode` given as much room, but for the case below; `DecompressAsync`, the blocks it leaves to workers decoded inline, gives `Decompress`'s verdict and content |
| `xz-stream-decompress` | `[flags][seed][file]` | `XzDecoder`, reused after `Reset`, handed the file in pieces of a byte to all of it, into destinations of nothing to 128 KiB, which the seed draws, checks verified or not, on one thread or on several (the blocks with both sizes, up to 64 KiB with their content, left to workers, decoded inline): every call within its spans, taking the whole piece when it needs more, filling the destination when it lacks room; at the end of the input, the verdict and content of liblzma's streaming decoder given the whole file |
| `xz-compress` | `[preset][check][options][content]` | liblzma's `lzma_stream_buffer_encode` file byte for byte, presets 0 to 9 and extreme, every check, LZMA2 options drawn from a byte (`lc`, `lp`, `pb`, match finder, nice length, depth, dictionary); the preset compressors reused; it decodes back |
| `xz-stream-compress` | `[preset][check and action][seed][content]` | `XzEncoder` given the pieces the seed draws, each followed by nothing, a sync flush or a block flush, then the end, into destinations of a byte to 128 KiB: the bytes of `lzma_stream_encoder` given the same; they decode back |
| `xz-blocks-compress` | `[preset][check and action][block][seed][content]` | `CompressAsync`, on the calling thread, writes the bytes of `lzma_stream_encoder_mt` given the content at once, in blocks of 1 byte to 64 KB or liblzma's size; `XzEncoder` with the block size, given the pieces the seed draws, each followed by nothing, a flush or a block flush (both end the block), then the end, into destinations of a byte to 128 KiB, those of `lzma_stream_encoder_mt` given the same; they decode back, in order and in parallel |
| `lzma-decompress` | `[flags][seed][file]` | `LzmaDecompressor`: a status, nothing consumed or written unless decoded; the verdict and content of liblzma's `lzma_alone_decoder` given the whole file, data after its end refused as the `xz` program refuses it, into the content's size, a byte less, room to spare or a few kilobytes; `LzmaDecoder`, reused after `Reset`, handed the file in pieces of a byte to all of it into destinations of a byte to 128 KiB, which the seed draws: every call within its spans, the same verdict and content once the input ends |
| `lzma-compress` | `[preset][options][seed][content]` | `LzmaEncoder` given the pieces the seed draws, then the end, into destinations of a byte to 128 KiB: the bytes of `lzma_alone_encoder` given the same, presets 0 to 9 and extreme, LZMA options drawn from a byte; they decode back |
| `lzma-raw-decompress` | `[flags][seed][lc lp pb][dictionary][data]` | `LzmaRawDecoder`, LZMA1 of a known or unknown size or LZMA2, handed the data in pieces of a byte to all of it into destinations of a byte to 128 KiB, which the seed draws: every call within its spans, the verdict and content of `lzma_raw_decoder` given the whole data, nothing taken past its end |
| `lzma-raw-compress` | `[format and preset][end and action][seed][content]` | `LzmaRawEncoder` given the pieces the seed draws, each followed by nothing or (LZMA2) a sync flush, then the end, into destinations of a byte to 128 KiB: the bytes of `lzma_raw_encoder` given the same, LZMA1 with or without the end of payload marker, LZMA2; they decode back |
| `zlib-decompress` | `[flags][stream]` | raw DEFLATE, zlib or gzip: a status, nothing consumed or written unless decoded; the verdict, reason (`LastError`) and content of zlib-ng's `inflate` called once over the whole stream, into 4 MiB, the content's size, one byte less or a few hundred bytes; `TryDecompress` agrees |
| `zlib-compress` | `[level and format][window and memory][flags][content]` | `ZlibCompressor`, levels 0 to 9, the five strategies, windows of 8 to 15 bits, memory levels 1 to 9, the three formats, reused from input to input: a stream into the bound, which zlib-ng's `inflate` and `ZlibDecompressor` read back to the content, whose codes are all complete and whose matches stay within the window (a plain reading of RFC 1951 checks it); into the stream's size, one byte less or a few hundred bytes, the same stream where it fits and nothing, refused, where it does not; and the content cut into sections of 1 byte to 40 KB, as `CompressAsync` cuts a larger one: a raw stream that holds to the same; for some flags, the content repeated over three sections of 256 KiB through `CompressAsync`: the same stream on one thread and on three, which holds to the same |
| `zlib-stream-decompress` | `[flags][seed][stream]` | `ZlibStreamDecoder`, reused after `Reset`, given the stream in pieces of nothing to 64 KiB (or a byte at a time, or whole) into rooms of nothing to 128 KiB, which the seed draws, against guard pages: each call within its spans, the whole piece taken when it needs more, the room filled when it needs room, progress unless its piece or room is empty; at the end the verdict, reason and content of zlib-ng's `inflate` given the whole stream, and for a stream that ends the bytes it takes |
| `zlib-stream-compress` | `[level and format][window and memory][seed][content]` | `ZlibStreamEncoder`, reused after `Reset`, given the calls the seed draws (pieces of nothing to 64 KiB, sync flushes, the final call; destinations of nothing to 128 KiB), against guard pages: each call within its spans and keeping the statuses' contract, what is written up to each flush decoding through zlib-ng to the content up to it, the whole stream read back by zlib-ng and `ZlibDecompressor` and passing the audit; one input in four through a new encoder too, the same bytes |
| `stream-decompress` | `[codec and flags][seed][data]` | the decompressing stream of each library (`ZstdStream`, `Lz4Stream`, `BrotliCompressionStream`, `XzStream`, on one thread or two, `LzmaStream`, `ZlibCompressionStream` for raw DEFLATE, zlib and gzip), read whole, then through the reads the seed draws (`Read` into an array or a span, `ReadByte`, `ReadAsync`, `CopyTo`, `CopyToAsync`, of a byte to 128 KiB) from an underlying stream that hands out a byte to all it is asked for: the same content, or the same refusal with content before it that is a prefix of the other's; after the refusal, every read refuses again with the same message and gives nothing more, after the end every read gives nothing (`regressions/stream-decompress/xz-read-again-after-truncation`, a `.xz` stream read again after its truncation, which wrote out of the decoder's window) |
| `isolation-decompress` | `[codec][earlier length, 2 bytes][earlier][probe]` | the probe through a new Zstd, Brotli, `.xz` or zlib decoder (one-shot or streaming), LZ4 frame decoder or `.lzma` decoder, with the shared array pool filled with one byte, then with another, and through a decoder kept from input to input that decoded the earlier input first (the LZ4 frame decoder in pieces into a small destination, then the probe without a reset; the streaming `.xz` and `.lzma` decoders after a megabyte of content, their windows grown): the same verdict, the same bytes taken and written, and the same whole destination, past the content too (`regressions/isolation-decompress/window-reach-after-restart`, GHSA-99cf-26f8-vjpp; `lzma-content-before-corruption`, the content an `.lzma` decoder gave out before corrupt data; `lzma-stretch-past-the-destination`, the input an `.lzma` decoder took into a destination too small) |
| `isolation-compress` | `[level][codec][earlier length, 2 bytes][earlier][probe]` | the probe through a new Zstd, Brotli, LZ4, `.xz`, `.lzma` or zlib compressor (one-shot or streaming, LZ4 blocks or frames), into a destination of zeros, then of ones, and through a compressor that compressed the earlier input first: the same bytes, so the same size |

The streaming decoder targets (`zstd-stream-decompress`, `lz4-frame-decompress`,
`brotli-stream-decompress`, `xz-stream-decompress`, `lzma-decompress`, `lzma-raw-decompress`,
`zlib-stream-decompress`) hold the decoders to their refusals besides: once a decoder has refused the
input, or found at its end that it cannot end there, it gives that verdict again and refuses every call,
taking and writing nothing, spans of no memory included ([`Verdicts.cs`](ManagedCompressions.Fuzz/Verdicts.cs)).
Half of their empty pieces and rooms are such spans, `default`, whose pointer is null, rather than
empty spans against a guard page.

The flags and the exact rules are in [`Targets.cs`](ManagedCompressions.Fuzz/Targets.cs). The LZ4 decoder
departs from lz4 on two kinds of blocks, by design. It decodes blocks that break the format's
end-of-block rules, which lz4 refuses. And it refuses a zero offset, which lz4 accepts.

Into less room than the content, in a block with a branch filter (BCJ), liblzma decodes on, up to 32
bytes, into the filter's buffer, and may find corrupt data there: it refuses the file where the XZ
decompressor, which stops at the destination's end, reports no room. The target lets that case through.

The Zstandard decoder refuses the formats before v0.8, whose magic numbers RFC 8878 does not define. The
libzstd NativeCompressions ships decodes them, and libFuzzer found one at once:
`regressions/zstd-decompress/legacy-v05-magic`.

In pieces, the streaming decoder refuses a few more frames that libzstd's streaming decoder goes past.
libzstd decodes a frame whose window is over the limit in one pass when it holds the whole frame and room
for its declared content, as it does with the whole stream; in pieces, both refuse it. So with a frame
that declares no content and holds an RLE block, whose byte is more than the frame's maximum block size
of 0 (`regressions/zstd-stream-decompress/rle-block-in-empty-frame-in-pieces`): the target excuses it only
for that frame, libzstd handed it alone a byte at a time, and only when no call held the whole frame:
held whole, the decoder decodes it as libzstd does
(`regressions/zstd-stream-decompress/rle-block-in-empty-frame-held-whole`). And in a stream
cut short, the decoder refuses two frames that libzstd finds incomplete: an RLE block over the maximum
size, which the decoder refuses from its header, where libzstd waits for its byte; and a content over
its declared size, which the decoder refuses from the block that takes it past, where libzstd checks the
size only after the last block. The target gives libzstd a new context for each stream: a context that decoded a larger window keeps its
larger buffer, and lets a content overflow its declared size
(`regressions/zstd-stream-decompress/content-over-declared-size`).

Before 1.6.0, libzstd let through more frames than the decoders, which the targets excused: in pieces, a
compressed block of size zero (`regressions/zstd-stream-decompress/empty-compressed-block`), a content
short of its declared size, and an offset past the window
(`regressions/zstd-stream-decompress/offset-past-the-window`); with a prepared dictionary, an offset into
its header; in one pass, a block larger than its maximum size. libzstd 1.6.0 refuses them all, as the
decoders do.

## In CI

`.github/workflows/fuzz.yml` runs each target for two minutes on every pull request, and for 50 minutes
each night. Pull requests fuzz the Release build, the one that ships, with inputs of up to 64 KiB; the
nightly runs fuzz the Debug build, with its bounds assertions, optimized as the Release one is, with
inputs of up to 4 MiB, for the paths that take more input than 64 KiB. A manual run takes either build
and any length. The corpus is kept from run to run in the Actions cache, so pull requests start from
what the nightly runs found, but for the inputs over 32 KiB, which would take all their time.
Before fuzzing, every input of the corpus and of `regressions/<target>/` runs once. A failing input is
uploaded as the `findings-<target>` artifact.

## Locally

On Linux (or WSL), with the .NET SDK and clang:

```sh
curl -fsSLO https://raw.githubusercontent.com/Metalnem/libfuzzer-dotnet/bd39d4e88d715ab460a929943645be2a186cde52/libfuzzer-dotnet.cc
clang -fsanitize=fuzzer libfuzzer-dotnet.cc -o libfuzzer-dotnet
dotnet publish fuzz/ManagedCompressions.Fuzz -c Release -f net11.0 -r linux-x64 --self-contained false -o out
out/ManagedCompressions.Fuzz seed zstd-decompress corpus/zstd-decompress
dotnet tool restore
dotnet sharpfuzz out/ManagedCompressions.Zstd.dll
dotnet sharpfuzz out/ManagedCompressions.Lz4.dll
dotnet sharpfuzz out/ManagedCompressions.Brotli.dll
dotnet sharpfuzz out/ManagedCompressions.Xz.dll
dotnet sharpfuzz out/ManagedCompressions.Zlib.dll
./libfuzzer-dotnet --target_path=out/ManagedCompressions.Fuzz --target_arg=zstd-decompress -max_len=65536 corpus/zstd-decompress
```

The seeds come first: instrumented, the libraries report each branch to memory that libFuzzer sets up,
and outside libFuzzer they fault on the first one. To fuzz with the bounds assertions, publish with
`-c Debug -p:Optimize=true` instead.

Without libFuzzer, on any system, an uninstrumented build runs inputs directly:

```sh
ManagedCompressions.Fuzz list                                 # the targets
ManagedCompressions.Fuzz seed <target> <directory>            # the inputs a target starts from
ManagedCompressions.Fuzz replay <target> <file or directory>  # each input once
ManagedCompressions.Fuzz smoke <target> <directory> <count>   # random mutations of the seeds, without coverage
```

## A failure

Replay the input to see the broken guarantee, fix the library, and add the input under
`regressions/<target>/`, named after what it broke. CI replays it on every pull request.
