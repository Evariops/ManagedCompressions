# Security policy

## Reporting a vulnerability

Report it privately: open the repository's **Security** tab and choose **Report a vulnerability**. This
creates an advisory that only you and the maintainers can see. Please do not open a public issue, which
cannot be taken back.

Include the input that reproduces the problem and the call that reads or writes it.

## What counts as a vulnerability

The decoders are built to read untrusted data. Any of these is a bug, and is treated as one:

- a crash, a hang, or a read or write out of bounds on a corrupt input;
- anything an earlier call or another stream leaves in what a codec produces;
- more generally, anything that breaks a guarantee set out in
  [docs/security.md](https://github.com/Evariops/ManagedCompressions/blob/main/docs/security.md), which
  also lists what is not guaranteed.

## Published advisories

| Advisory | Affected | Fixed in |
|:--|:--|:--|
| [GHSA-99cf-26f8-vjpp](https://github.com/Evariops/ManagedCompressions/security/advisories/GHSA-99cf-26f8-vjpp) | `ZstdDecoder` | 0.4.1 |

## Upstream fixes

These libraries reproduce libzstd, brotli, lz4 and liblzma, so a bug fixed there may be a bug here. A
workflow looks for their new releases every day (`tools/upstream-check.sh`) and opens an issue for each,
with the commits that touch the code these libraries port, the ones that speak of a security concern
first (`tools/upstream-watch.sh`).
