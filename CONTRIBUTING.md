# Contributing

## Building and testing

You need the .NET 11 SDK (see `global.json`) and the .NET 10 runtime, since every library targets both.
The tests compare the managed codecs with the native libraries, which the scripts in `tools/native-ref`
build from source; they need a C compiler, CMake, `curl`, `git`, `tar` and `sha256sum`.

Fetch the test data and build the native references once:

```sh
tools/native-ref/testdata.sh         # zstd's golden files
tools/native-ref/build.sh mt         # libzstd with threads, the reference for parallel compression
tools/native-ref/brotli-testdata.sh  # brotli's test streams
tools/native-ref/build-brotli.sh     # brotli 1.1.1 with its whole API
tools/native-ref/build-lz4.sh        # lz4 1.12.0 with lz4frame
tools/native-ref/xz-testdata.sh      # xz-utils' test files
tools/native-ref/build-xz.sh         # liblzma 5.8.5
```

Then build and test:

```sh
dotnet test -c Release --solution ManagedCompressions.slnx
```

Run the tests in Debug as well when you touch the codecs: the Debug build asserts the bounds of every
unchecked memory access. [docs/testing.md](docs/testing.md) explains what each check catches, and
[fuzz/README.md](fuzz/README.md) how to fuzz locally. To measure a change, see
[docs/performance.md](docs/performance.md#running-the-benchmarks).

## Pull requests

The repository's hooks run with [prek](https://github.com/j178/prek): betterleaks for secrets, zizmor for
the workflows, and a check that the zlib package names no other implementation's internals. Run
`prek install` once to have them run before each commit; CI runs them too.

Give the pull request a [Conventional Commits](https://www.conventionalcommits.org/) title, such as
`fix(lz4): ...` or `perf(zstd): ...`. The title files the change in the release notes and decides the
next version: a feature moves the minor version, and so does a breaking change until 1.0; anything else
moves the patch. The `skip-changelog` label leaves a pull request out of the notes.

CI builds everything, runs the tests on x64 and arm64, on Linux, Windows and macOS, and in the
configurations [docs/testing.md](docs/testing.md#what-runs-on-every-pull-request) lists, fuzzes each
target, and packs the libraries. It does not run the benchmarks, whose figures mean nothing on a
shared runner. A pull request that only adds or modifies Markdown files runs the hooks, and none of the rest.

## Releases

Each merged pull request updates a draft GitHub release. Publishing that draft creates the tag, runs
every check again on it, then pushes the packages to nuget.org through Trusted Publishing.

The packages are not pushed unless two runs, too long for the release's own, are green and ran the code
released, Markdown files aside (`tools/release-gate.sh`):

| Run | On | Lets one release through |
|:--|:--|:--|
| the last night of fuzzing | the same `src/` and `fuzz/`, less than 48 hours ago | `RELEASE_DESPITE_FUZZING` |
| the last large tests | the same `src/`; start them by hand on `main` rather than wait for the week's | `RELEASE_DESPITE_LARGE_TESTS` |

Look at each failure first: one the libraries are not at fault for is no reason to wait. Setting the
repository variable to the release's tag, then running the failed jobs again, lets that release through,
and no other.

Packing compares the public API with that of the last release, `PackageValidationBaselineVersion` in
[src/Directory.Build.props](src/Directory.Build.props), and fails on a breaking change that no
suppression file states. Move that version after each release.

Each library's tests hold its public API to a file, `PublicApi.txt`: a change you mean is written there by
running `PublicApiTests` with `MANAGEDCOMPRESSIONS_WRITE_API=1`, and shows in the pull request.

## Repository layout

| Path | Contents |
|:--|:--|
| `src/ManagedCompressions.*` | the five libraries, each with its README |
| `src/Shared` | code compiled into every library: the bounds assertions, the platform check, the streams' pools |
| `tests/` | differential tests against the native libraries, and a Native AOT smoke test |
| `fuzz/` | coverage-guided fuzzing with libFuzzer, against the native libraries |
| `bench/ManagedCompressions.Bench` | level-by-level comparison with the native libraries |
| `bench/ManagedCompressions.Benchmarks` | BenchmarkDotNet on silesia.tar, under the JIT and Native AOT |
| `bench/ManagedCompressions.Zstd.Perf` | Zstandard against libzstd built from source, and micro-benchmarks |
| `bench/results` | the raw benchmark results, per machine |
| `docs/` | performance, formats, conventions, security guarantees, testing, following upstream ([porting](docs/porting.md)) |
| `tools/native-ref` | the native references built from source, and the scripts that fetch the test data |
| `tools/brotli` | the generator of Brotli's tables, from brotli's sources |
| `tools/upstream-watch.sh` | lists the upstream commits that touch the code the libraries port |
| `tools/upstream-check.sh` | lists the upstream releases newer than the versions the libraries reproduce |
