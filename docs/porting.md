# Following the upstream libraries

Four of the libraries reproduce a native one to the byte: what it writes, and what it accepts and refuses.
A bug fixed upstream is therefore a bug to look for here, and a release may change the bytes. This page
says where each part lives, and how to move from one version to the next.

## The references

| Library | Reference | Set in |
|:--|:--|:--|
| Zstandard | libzstd 1.6.0 | `tools/native-ref/zstd-source.sh` |
| LZ4 | lz4 1.12.0, with lz4frame | `tools/native-ref/lz4-source.sh` |
| Brotli | brotli 1.1.1, the version .NET ships | `tools/native-ref/brotli-source.sh` |
| XZ, LZMA | liblzma 5.8.5 | `tools/native-ref/xz-source.sh` |
| zlib | none to the byte; zlib-ng, as .NET ships it, for what is accepted and refused | .NET |

Brotli stays with .NET's version: the compressors promise the bytes of .NET's `BrotliEncoder`, and
brotli 1.2 writes others at qualities 5 to 9. The test `DotNetWritesTheOraclesBytes` fails when .NET moves.

## Where the code is

**Zstandard**, under `src/ManagedCompressions.Zstd`:

| libzstd | Here |
|:--|:--|
| `zstd_compress.c` | `ZstdCompressor.*.cs`, `ZstdEncoder.cs`, `Internal/CompressionDictionary.cs`; the levels of `clevels.h` in `Internal/CompressionParameters.cs` |
| `zstd_fast.c` | `Internal/FastMatchFinder*.cs` |
| `zstd_double_fast.c` | `Internal/DoubleFastMatchFinder*.cs`: **five loops**, below |
| `zstd_lazy.c` | `Internal/LazyMatchFinder.cs`, `LinkedChainSearch.cs`, `PackedRowSearch.cs` |
| `zstd_opt.c`, `zstd_ldm.c` | `Internal/OptimalMatchFinder.cs`, `Internal/LongDistanceMatcher.cs` |
| `zstd_preSplit.c` and the block splitter | `Internal/BlockSplitter.cs`, `ZstdCompressor.Split.cs` |
| `zstdmt_compress.c` | `ZstdCompressor.Jobs.cs`, `ZstdCompressor.Async.cs` |
| `huf_compress.c`, `fse_compress.c`, `hist.c`, `zstd_compress_sequences.c` | `Internal/HuffmanEncoder.cs`, `FseEncoder.cs`, `Histogram.cs`, `SequenceEncoder.cs` |
| `zstd_decompress.c`, `zstd_ddict.c` | `ZstdDecompressor.cs`, `ZstdDecoder.cs`, `Internal/FrameHeader.cs`, `Internal/DecoderDictionary.cs` |
| `zstd_decompress_block.c` | `ZstdDecompressor.Block.cs`, `.Sequences.cs`, `.Execution*.cs`, `.Pairs.cs`, `Internal/SequenceTables.cs` |
| `huf_decompress.c`, `fse_decompress.c`, `entropy_common.c` | `Internal/Huffman.cs`, `Internal/Fse.cs` |

**LZ4**, under `src/ManagedCompressions.Lz4`: `lz4.c` in `Internal/Lz4FastEncoder.cs`, `Lz4FastStream.cs` and
`Lz4Decoder.cs`; `lz4hc.c` in `Internal/Lz4HighEncoder*.cs`; `lz4frame.c` in `Internal/Lz4FrameWriter.cs`,
`Lz4FrameFormat.cs`, `Lz4FrameEncoder.cs` and `Lz4FrameDecoder.cs`.

**Brotli**, under `src/ManagedCompressions.Brotli`: `c/dec` in `BrotliDecompressor*.cs` and `Internal/`; `c/enc` in
`Internal/Encoder/`, whose files carry the names of brotli's (`hash_longest_match_inc.h` in
`HashLongestMatch.cs`). `tools/brotli` writes the `*.Data.cs` tables from brotli's sources.

**XZ**, under `src/ManagedCompressions.Xz`: `lz_encoder*.c` in `Internal/LzWindow*.cs`; `lzma_encoder*.c` in
`Internal/LzmaSymbolEncoder*.cs`; `lzma2_encoder.c` and `lzma2_decoder.c` in the files of the same name;
`lzma_decoder.c` in `Internal/LzmaSymbolDecoder.cs`; `simple/` and `delta/` in `Internal/Filters.cs`; the
container (`common/`) in `XzCompressor.cs`, `XzEncoder.cs`, `XzDecompressor.cs` and `XzDecoder.cs`.

### One function upstream, several here

The hot loops are written more than once, for the processors and the cases that gain from it. All write the
same bytes, so a fix upstream goes into each:

- **Double-fast, levels 3 and 4 of Zstandard**: `CompressBlock` without a dictionary, `CompressBlockTagged`
  with tagged entries, `CompressBlockAttached` and `CompressBlockAttachedX64` with an attached dictionary,
  `CompressBlockExtDict` with a segment of its own.
- **Searches made ahead of the parsing**: Zstandard's `LinkedChainSearch.cs`, LZ4's
  `Lz4HighEncoder.Search.cs`, Brotli's `HashToBinaryTree.Ahead.cs`, liblzma's `LzWindow.Lanes.cs` and
  `LzWindow.Trees.cs`, each beside the search one position at a time.
- **Vector paths**: AVX-512, AVX2, AdvSimd and scalar. CI runs each on some machine, or with the instruction
  sets turned off.

A search for the upstream function's name finds the comment that cites it, which is on one of the loops only.

## Moving to a new release

`tools/upstream-check.sh` runs every day and opens an issue for each release newer than a reference. Closing
the issue sets the release aside: write in it why.

1. **Read what changed.** `tools/upstream-watch.sh zstd v1.6.0 v1.6.1` lists the commits that touch what is
   ported, those that speak of a security concern first. Sort each into: ported, already so here, no such
   code here, or does not arise here. That list goes into the pull request.
2. **Move the reference**: the version and the SHA-256 in `tools/native-ref/<library>-source.sh`. The cache of CI
   follows the scripts.
3. **Run the tests before any port.** What fails is what the release changes, bytes or verdicts:
   `dotnet test --project tests/ManagedCompressions.<Library>.Tests`, then the large tests
   ([testing](testing.md#running-the-tests)).
4. **Port each change**, in every loop concerned, with a test that fails without it. When upstream refuses
   an input it accepted, the comparisons with the old verdict go too, in the tests and in `fuzz/`.
5. **Change the version where it is written.** It is in some forty files:
   `git grep -n -F '1.6.0' -- ':!bench/results'`. The measured speeds keep the version they were measured
   against.
6. **NOTICE** follows the license of the version ported.
7. **Say it in the pull request** when compressed bytes change: some users compare them.
