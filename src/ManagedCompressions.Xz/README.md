# ManagedCompressions.Xz

XZ decompression for .NET, in fully managed C#: the [`.xz` format](https://tukaani.org/xz/xz-file-format.txt)
1.2.1, the files of the `xz` program and of `.tar.xz` archives, with LZMA2 and every filter the format
defines.

- It contains no native code: no bundled library and no P/Invoke, so it runs wherever .NET runs on a
  little-endian processor, and it is compatible with trimming and Native AOT.
- It accepts and refuses the files liblzma 5.8.4 does (`lzma_stream_decoder` with `LZMA_CONCATENATED`),
  and `LastError` names the check that failed. The tests compare it with liblzma on xz-utils' own test
  files, on files liblzma writes with every check, filter and layout of blocks, and on hundreds of
  thousands of corrupted and truncated ones.
- One call reads a whole file into a destination that is also its dictionary: it allocates nothing,
  whatever the file declares. `XzDecoder` and `XzStream` read files of any size as they arrive, in a
  window bounded by the dictionary size a block declares, up to a limit of yours. A warm decompressor
  or decoder allocates nothing at all.

ManagedCompressions.Xz is an independent implementation of the format. It is not affiliated with the
XZ Utils project. Compression is not there yet.

## Requirements

ManagedCompressions.Xz targets .NET 10 (`net10.0`) and .NET 11 (`net11.0`). Its one dependency is
System.IO.Hashing, for CRC32.

```sh
dotnet add package ManagedCompressions.Xz
```

## Usage

```csharp
using ManagedCompressions.Xz;

byte[] file = File.ReadAllBytes("data.xz");
XzDecompressor.TryGetUncompressedLength(file, out long length);   // from the indexes: a claim
byte[] content = new byte[length];

var decompressor = new XzDecompressor();                           // reuse it
OperationStatus status = decompressor.Decompress(file, content, out int consumed, out int written);
```

`Decompress` reads the whole source as a file: one stream or several, with the padding the format allows
between and after them, as the `xz` program reads a file. It returns:

| Status | When | `LastError` |
|:--|:--|:--|
| `Done` | the file is decoded; `consumed` is the source's length, `written` the content's | `None` |
| `NeedMoreData` | the source ends inside a stream | `Truncated` |
| `DestinationTooSmall` | the content does not fit | `DestinationTooSmall` |
| `InvalidData` | the file is not valid `.xz` | the check that failed |

Unless it returns `Done`, it reports 0 bytes consumed and written: call again with the whole file, or a
larger destination. `TryGetUncompressedLength` reads the size of the content from the end of the file,
the footer and the index of each stream: a claim, checked for nothing but the CRC32 of the fields it
reads, so allocate from it only up to a limit of your own.

### Streams

```csharp
using (var xz = new XzStream(File.OpenRead("data.tar.xz"), CompressionMode.Decompress))
using (var tar = new TarReader(xz))
{
    // ...
}
```

`XzDecoder` does the same piece by piece, with `OperationStatus` calls shaped as System.IO.Compression's
decoders: `Done` at the end of each stream, and again after stream padding, where the input may end;
`NeedMoreData` when it has taken the whole source inside a stream; `DestinationTooSmall` with more
content to come; `InvalidData`, with `LastError`. Each LZMA2 chunk decodes whole into a window: the
dictionary a block declares and half as much again, 2 MiB at least, or the block's declared size when
smaller. A block declaring a dictionary over `XzDecompressionOptions.MaxDictionarySize`, 128 MiB by
default and 1 GiB at most, is refused (`DictionaryTooLarge`), as liblzma refuses a stream over its memory
limit.

### Options

```csharp
var decompressor = new XzDecompressor(new XzDecompressionOptions
{
    IgnoreChecks = true,              // liblzma's LZMA_IGNORE_CHECK: the blocks' checks go unverified
    RejectUnsupportedChecks = true,   // refuse a check ID the format reserves, which liblzma skips
    MaxDictionarySize = 64 << 20,     // XzDecoder and XzStream: the largest dictionary a block may declare
});
```

## What it reads

- **Streams**: one or several, concatenated, with stream padding (multiples of four zero bytes) between
  and after them.
- **Checks**: none, CRC32, CRC64 and SHA-256, verified. The IDs the format reserves have a size and no
  algorithm: liblzma skips them unverified, and so does the decompressor unless told to refuse them.
- **Blocks**: with and without their sizes in the header, as `xz` writes them single-threaded and
  multithreaded. The sizes a header declares must be the sizes of the block.
- **Filters**: LZMA2, alone or after delta and the eight branch filters (x86, PowerPC, IA-64, ARM,
  ARM-Thumb, SPARC, ARM64, RISC-V), with their start offsets, in chains of up to four.
- **The index** of each stream, verified against the blocks in constant memory, as liblzma's
  `lzma_index_hash` does: the count, the sums of the sizes, and a SHA-256 of the records in order.

Not read: `.lzma` files (LZMA_Alone), lzip's `.lz`, raw LZMA streams; one-shot inputs over 2 GiB
(`XzStream` reads them).

## Where it differs from liblzma

Into a destination too small for the content, the decompressor stops where it finds no room, and so
does liblzma, which decodes the next LZMA symbol first, with its checks, as the decompressor does. In a
block with a branch filter, liblzma decodes on, up to 32 bytes, into the filter's buffer: corrupt data
there makes it refuse the file (`LZMA_DATA_ERROR`) where the decompressor reports no room.
