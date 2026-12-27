# Contributing

Bug reports and pull requests are welcome.

## Building

Install the GStreamer, fontconfig and libxkbcommon development packages for your distro (see [docs/installing.md](docs/installing.md)), then:

```sh
cargo build --release
cargo test
cargo fmt --check
```

`flick --test-source` records a test pattern instead of the screen, which is handy when you have no portal available.

## Scope

The app runs on x86_64 Linux and Windows 11. The Linux version is the Rust code in `src/`, with the OS-specific parts in `src/platform/linux/`. The Windows version is a separate C# app in `windows/` (see [docs/windows.md](docs/windows.md)).

## Reporting bugs

Please include your distro, desktop/compositor, GPU, GStreamer version (`gst-inspect-1.0 --version`) and the output of `flick status`. Run with `GST_DEBUG=3` if the problem is capture or encoding.

## Releasing (maintainer)

Bump `version` in `Cargo.toml` and `<Version>` in `windows/Flick/Flick.csproj`, merge, then push a matching tag (`git tag v0.3.1 && git push origin v0.3.1`). The Release workflow builds and uploads the tarball, AppImage and Windows zip with checksums.
