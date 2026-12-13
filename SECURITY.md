# Security

## What is guaranteed

A corrupt or hostile input produces an error, never anything worse. The decoders read untrusted data:

- `ZstdDecompressor.Decompress` returns `OperationStatus.InvalidData` for a frame libzstd refuses, a
  block over RFC 8878's size limit among them.
- `ZstdDecoder.Decompress` returns `OperationStatus.InvalidData` for a stream libzstd's streaming
  decoder refuses: an offset past the frame's window among them, and a frame whose window exceeds the
  decoder's `MaxWindowLog`, unless one call holds the whole frame and room for its declared content,
  which it then decodes in one pass into that room, as libzstd does.
- `BrotliDecompressor.Decompress` returns `OperationStatus.InvalidData` for a stream brotli 1.1.1
  refuses, and `OperationStatus.DestinationTooSmall` for one whose meta-blocks declare more content
  than the destination holds, before decoding them.
- `Lz4Block.TryDecompress` returns false, and `Lz4Block.Decompress` throws `InvalidDataException`, for a
  literal or a match past either end, an offset of zero or before the start, and a block that does not
  end with literals.
- `Lz4FrameDecoder.Decompress` returns `OperationStatus.InvalidData` for a frame lz4's `LZ4F_decompress`
  refuses, with the same error (`LastError`), and for a block `Lz4Block` refuses: a match reaching before
  the content and the dictionary it may use, or a block decoding to more than the frame's block size. A
  frame whose blocks hold more than its declared content size is refused at the first block past it,
  before that block's content goes out, as lz4 refuses it since its commit 1fe360b.
- `XzDecompressor.Decompress` returns `OperationStatus.InvalidData` for a file liblzma 5.8.4's
  `lzma_stream_decoder` refuses, with the check that failed (`LastError`), and
  `OperationStatus.DestinationTooSmall` for one whose content does not fit, without decoding past the
  destination's end.
- `XzDecoder.Decompress` returns `OperationStatus.InvalidData` for a stream liblzma's streaming decoder
  refuses, however it arrives, and for a block declaring a dictionary over the decoder's
  `MaxDictionarySize` (`DictionaryTooLarge`).
- `LzmaDecompressor.Decompress` and `LzmaDecoder.Decompress` return `OperationStatus.InvalidData` for a
  `.lzma` file liblzma's `lzma_alone_decoder` refuses, and for data after it, as the `xz` program
  refuses it; `LzmaRawDecoder.Decompress` for raw data `lzma_raw_decoder` refuses.
- `ZlibDecompressor.Decompress` returns `OperationStatus.InvalidData` for a raw DEFLATE, zlib or gzip
  stream zlib-ng's `inflate` refuses, with its reason (`LastError`), a zlib stream that needs a preset
  dictionary among them, and `OperationStatus.DestinationTooSmall` for one whose content does not fit,
  without writing past the destination's end.
- `ZlibStreamDecoder.Decompress` returns `OperationStatus.InvalidData` for a stream zlib-ng's `inflate`
  refuses, with its reason, however the stream arrives and into whatever rooms.
- `ZlibCompressionStream` throws `InvalidDataException` for such a stream, and for one its underlying
  stream ends inside, which .NET's `DeflateStream`, `ZLibStream` and `GZipStream` end quietly. So do
  the other decompressing streams, `ZstdStream`, `BrotliCompressionStream`, `Lz4Stream`, `XzStream` and
  `LzmaStream`, for what their decoder refuses and for an underlying stream that ends inside a frame, a
  stream or a file. An underlying stream that holds no byte at all reads as empty in all six, as .NET's
  streams read it, where the `xz`, `gzip` and `zstd` programs refuse an empty file.

A refusal is final. A streaming decoder (`ZstdDecoder`, `BrotliStreamDecoder`, `Lz4FrameDecoder`,
`XzDecoder`, `LzmaDecoder`, `LzmaRawDecoder`, `ZlibStreamDecoder`) that has refused its input refuses
every call after it, taking and writing nothing, whatever it is given, until it is reset. A
decompressing stream throws its exception again at every read after the first, and gives out nothing
more: one cut short is never decoded twice from where the cut left it. The tests check it on the six
streams at every cut of their input and for any number of reads after it, and the fuzzers on each
streaming decoder after each refusal they reach.

No codec, decoder or compressor, reads or writes outside the spans it is given, whatever the sizes of
the input and of the destination, and no decoder allocates what the input asks for: a decompressor's
memory is bounded by the format's block size and by the dictionary the caller passes, and its output by
the destination the caller passes. A `ZstdDecoder` also holds the window of the frame it decodes, which
`ZstdDecompressionOptions.MaxWindowLog` bounds: 128 MiB and a block by default. A `BrotliDecompressor`
holds its prefix codes, at most 256 of each kind and a few megabytes, whatever the stream's size: the
destination is its window. An `Lz4FrameDecoder` holds what its blocks need as their bytes arrive, not
what the frame declares: a block, gathered, and a window of 128 KiB and what a block decodes to, 255
times its compressed size at most; 8.2 MiB at most for frames of 4 MiB blocks, and 16.2 MiB for legacy
frames, read only on request. An `XzDecompressor` and an `LzmaDecompressor` hold LZMA's probabilities,
28 KiB, whatever the file declares: the destination is their dictionary, and the former verifies each
index against its stream's blocks in constant memory. An `XzDecoder` and an `LzmaDecoder` hold a window
grown with the content, up to the dictionary a block or the header declares and half as much again, at
most 1.5 times `XzDecompressionOptions.MaxDictionarySize` (128 MiB by default): a block or a header that
declares more is refused. An `XzDecoder` also holds a chunk of input, 64 KiB, and on several threads its
blocks in flight, at most `XzDecompressionOptions.MaxParallelMemory` together (512 MiB by default),
counted as the shared array pool hands out their buffers, up to the power of two above what each block
declares: it waits for the oldest block before another would take more, and decodes a block too large
for that memory alone on the calling thread, in its window. A `ZlibDecompressor` holds its decode
tables, 32 KiB, whatever the stream: the destination is its window. A `ZlibStreamDecoder` holds them and
64 KiB for the last 32 KiB of content, DEFLATE's farthest distance, and a dynamic block's header cut by
the end of a call, 320 bytes. The tests fuzz the decoders and the compressors with each buffer placed
against an inaccessible memory page, so that a single byte read or written out of bounds faults; tests
run on request (`MANAGEDCOMPRESSIONS_LARGE_TESTS=1`) compress LZ4 frames of 2 GiB into destinations
below their bound.

The libraries run in 64-bit processes on little-endian processors, and refuse to start anywhere else
(`PlatformNotSupportedException`): their codecs read the formats' fields in the processor's byte order,
and compare pointers moved by the lengths the input declares, which 32-bit addresses would let wrap
around past a buffer's end.

### Isolation

What a codec did before has no bearing on what it does next. A decoder or an encoder kept from call to
call and from frame to frame, one that a library's stream (`ZstdStream`, `Lz4Stream`, `XzStream`, `ZlibCompressionStream`,
`LzmaStream`) takes from the pool every stream of the process shares, the workers the parallel codecs
keep, and the compressor `Lz4Block.Compress` keeps for each thread, produce what a new one would: a
decoder the same content and the same verdict, an encoder the same bytes, so the same size. On several
threads, what one call of an `XzDecoder` gives out depends on which blocks are decoded by then, and so
does the content before a refusal found at the end of the input; never on what came before.
Nothing they produce comes from memory they did not write in the same call: arrays rented from the
shared array pool, arrays allocated without clearing, the stack (the libraries skip the clearing of
their locals), or what the caller's destination held before. Past `bytesWritten`, a decoder that writes
into the caller's destination may leave bytes there: they come from the input and the content alone.
The history a dictionary gives the frames is its content: an offset into the header of a zstd-format
dictionary is corrupt.

The codecs are not thread-safe: one per thread, or per operation. What the libraries share, the streams'
pools and the prepared `ZstdDictionary`, serves many threads at once. A stream runs one call at a time,
synchronous or asynchronous: another one meanwhile, on any thread, throws `InvalidOperationException`
rather than run the codec twice at once; and disposed of while a call runs, a stream leaves that call
its codec and buffers, which then never go back to the pools another stream takes from. A parallel
codec given up half-way, by a reset, a refusal or the disposal of its stream, waits for its workers
before it returns their buffers to the shared array pool. An `XzEncoder` whose call throws refuses every
call after it until `Reset`, and an `XzStream` then leaves the stream it was writing without its end:
a file a failure cut short is refused by the decoders, never read as complete.

The tests check each of these properties for every public API, and check that they fail on code changed
to break them; the fuzzers check them too (`isolation-decompress`, `isolation-compress`).

### The formats' rules

The decoders refuse what RFC 8878, RFC 7932, the LZ4 block and frame formats, the `.xz` and `.lzma`
formats and RFC 1950 to 1952 refuse, but for three inputs the references accept too: Zstandard Huffman
codes of 12 bits, which RFC 8878 caps at 11 and libzstd decodes; LZ4 blocks that break the format's
end-of-block rules, which lz4 refuses and these decoders decode within their bounds; and DEFLATE's length
code 284 with extra bits of 31, a length of 258 that RFC 1951 gives to code 285 alone, which zlib-ng
decodes, and so does the zlib decoder. Elsewhere they are at least as strict as the references, and
stricter in places: the tests compare them with libzstd 1.6.0, with zstd's educational decoder, which
follows RFC 8878 rather than libzstd, with brotli 1.1.1, with lz4 1.11.1, with liblzma 5.8.4 and with
zlib-ng, the zlib .NET ships.

## What is not

- **A frame's declared content size is a claim.** `ZstdDecompressor.TryGetFrameContentSize` and
  `Lz4Frame.TryGetFrameInfo` read it from the header, unchecked, and so does
  `XzDecompressor.TryGetUncompressedLength` from the indexes, checking their CRC32 alone, and
  `LzmaDecompressor.TryGetUncompressedLength` from the header: allocate from it only up to a limit you
  choose.
- **Integrity without a checksum.** A Zstandard frame's checksum is verified when the frame has one,
  and so are an LZ4 frame's checksums, of its blocks and of its content, when it has them, but a
  corruption that leaves a frame without one valid decodes to wrong content, as it does in an `.xz` block
  whose stream has no check (the format allows it). A zlib stream's Adler-32 and a gzip member's CRC-32
  are verified, and a gzip header's CRC-16 when it has one, but neither the LZ4 block format, Brotli nor
  raw DEFLATE has a checksum at all: a Brotli or DEFLATE stream's corruption that stays valid decodes
  to wrong content too. No format authenticates anything: protection against tampering
  needs a MAC or a signature around the compressed data.
- **Confidentiality within an input.** Compressing a secret together with data an attacker controls,
  in the same input or the same stream, can reveal the secret through the compressed size (CRIME,
  BREACH): only what separate calls and streams compress is kept apart (see Isolation). Nothing here
  runs in constant time.
- **Bounded compression costs.** A compressor's memory and time grow with its level and its input;
  a service that lets an untrusted party choose either has to bound them. An `XzCompressor` takes at
  most the memory liblzma's encoder takes for the same options, about 94 MiB at presets 5 and 6 and
  674 MiB at preset 9, the hash tables (16 and 64 MiB) from the start and the rest as the input grows,
  and dictionaries of 1 GiB at most (`LzmaOptions.MaxDictionarySize`), the most the decoders take: a
  larger one is refused when it is set, and one a binary-tree match finder cannot index when the encoder
  is built, rather than after gigabytes. On several threads, an `XzEncoder`, an `XzStream` and
  `XzCompressor.CompressAsync` hold the degree's compressors and up to twice the degree's blocks with
  their output, some 1.5 GiB at preset 6 on 8 threads: the degree bounds it, as it bounds liblzma's
  `lzma_stream_encoder_mt`, and with 0 or less the degree is the machine's processors.
  An `Lz4FrameCompressor` holds its level's tables and one block, whatever the source's size.
  A `ZlibCompressor` holds 330 KiB with the default level, window and memory level, 460 KiB at most, whatever
  the input: its hash table, its chains and a block's symbols.
  A `ZlibStreamEncoder` holds 450 KiB with the defaults, 590 KiB at most: those and its input and output
  buffers, of 64 KiB each.

## Reporting

Report a vulnerability through the repository's Security tab, with "Report a vulnerability". That
opens a private advisory visible only to you and the maintainers. A public issue is the wrong place,
and cannot be taken back.

Include the frame or block that reproduces it, and the call that reads or writes it. A crash, a hang
or an out-of-bounds access on a corrupt input, and anything an earlier call or another stream leaves in
what a codec produces, are bugs within the scope of the guarantees above, and are treated as such.

The advisories of the vulnerabilities fixed are published in the repository's Security tab:
[GHSA-99cf-26f8-vjpp](https://github.com/Evariops/ManagedCompressions/security/advisories/GHSA-99cf-26f8-vjpp),
`ZstdDecoder`, fixed in 0.4.1. Fixes in libzstd, brotli, lz4 and liblzma are watched with
`tools/upstream-watch.sh`, which lists the commits of a release that touch the code these libraries port.
