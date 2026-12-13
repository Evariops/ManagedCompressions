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

Fixes in libzstd, brotli, lz4 and liblzma are tracked with `tools/upstream-watch.sh`, which lists
the commits of an upstream release that touch the code these libraries port.
