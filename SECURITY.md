# Security

## What is guaranteed

A corrupt or hostile input produces an error, never anything worse. The decoders read untrusted data:

- `ZstdDecompressor.Decompress` returns `OperationStatus.InvalidData` for a frame libzstd refuses, and
  for a block over RFC 8878's size limit, which libzstd only partly enforces.
- `ZstdDecoder.Decompress` returns `OperationStatus.InvalidData` for a stream libzstd's streaming
  decoder refuses, a frame whose window exceeds the decoder's `MaxWindowLog` among them.
- `BrotliDecompressor.Decompress` returns `OperationStatus.InvalidData` for a stream brotli 1.1.1
  refuses, and `OperationStatus.DestinationTooSmall` for one whose meta-blocks declare more content
  than the destination holds, before decoding them.
- `Lz4Block.TryDecompress` returns false, and `Lz4Block.Decompress` throws `InvalidDataException`, for a
  literal or a match past either end, an offset of zero or before the start, and a block that does not
  end with literals.
- `Lz4FrameDecoder.Decompress` returns `OperationStatus.InvalidData` for a frame lz4's `LZ4F_decompress`
  refuses, with the same error (`LastError`), and for a block `Lz4Block` refuses: a match reaching before
  the content and the dictionary it may use, or a block decoding to more than the frame's block size.
- `XzDecompressor.Decompress` returns `OperationStatus.InvalidData` for a file liblzma 5.8.4's
  `lzma_stream_decoder` refuses, with the check that failed (`LastError`), and
  `OperationStatus.DestinationTooSmall` for one whose content does not fit, without decoding past the
  destination's end.
- `XzDecoder.Decompress` returns `OperationStatus.InvalidData` for a stream liblzma's streaming decoder
  refuses, however it arrives, and for a block declaring a dictionary over the decoder's
  `MaxDictionarySize` (`DictionaryTooLarge`).

None reads nor writes outside the spans it is given, and none allocates what the input asks for:
a decompressor's memory is bounded by the format's block size and by the dictionary the caller passes,
and its output by the destination the caller passes. A `ZstdDecoder` also holds the window of the frame
it decodes, which `ZstdDecompressionOptions.MaxWindowLog` bounds: 128 MiB and a block by default. A
`BrotliDecompressor` holds its prefix codes, at most 256 of each kind and a few megabytes, whatever the
stream's size: the destination is its window. An `Lz4FrameDecoder` holds a block, gathered, and a window
of a block and 128 KiB: 8.2 MiB at most, for frames of 4 MiB blocks, and 16.2 MiB for legacy frames,
read only on request, whatever the frame declares. An `XzDecompressor` holds LZMA's probabilities,
28 KiB, whatever the file declares: the destination is its dictionary, and it verifies each index
against its stream's blocks in constant memory. An `XzDecoder` holds a window of the dictionary a block
declares and half as much again, at most 1.5 times `XzDecompressionOptions.MaxDictionarySize` (128 MiB
by default), and a chunk of input, 64 KiB: a block that declares more is refused. The tests fuzz the
decoders with each buffer placed against an inaccessible memory page, so that a single byte read or
written out of bounds faults.

## What is not

- **A frame's declared content size is a claim.** `ZstdDecompressor.TryGetFrameContentSize` and
  `Lz4Frame.TryGetFrameInfo` read it from the header, unchecked, and so does
  `XzDecompressor.TryGetUncompressedLength` from the indexes, checking their CRC32 alone: allocate from
  it only up to a limit you choose.
- **Integrity without a checksum.** A Zstandard frame's checksum is verified when the frame has one,
  and so are an LZ4 frame's checksums, of its blocks and of its content, when it has them, but a
  corruption that leaves a frame without one valid decodes to wrong content, as it does in an `.xz` block
  whose stream has no check (the format allows it), and neither the LZ4
  block format nor Brotli has a checksum at all: a Brotli stream's corruption that stays valid decodes
  to wrong content too. No format authenticates anything: protection against tampering
  needs a MAC or a signature around the compressed data.
- **Confidentiality.** Compressing a secret together with data an attacker controls can reveal the
  secret through the compressed size (CRIME, BREACH). Nothing here runs in constant time.
- **Bounded compression costs.** A compressor's memory and time grow with its level and its input;
  a service that lets an untrusted party choose either has to bound them. An `XzCompressor` takes at
  most the memory liblzma's encoder takes for the same options, about 94 MiB at presets 5 and 6 and
  674 MiB at preset 9, the hash tables (16 and 64 MiB) from the start and the rest as the input grows.

## Reporting

Report a vulnerability through the repository's Security tab, with "Report a vulnerability". That
opens a private advisory visible only to you and the maintainers. A public issue is the wrong place,
and cannot be taken back.

Include the frame or block that reproduces it, and the call that reads or writes it. A crash, a hang
or an out-of-bounds access on a corrupt input is a bug within the scope of the guarantee above, and is
treated as one.
