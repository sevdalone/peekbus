<img src="src/Peekbus/Assets/Icon/peekbus.png" width="96" alt="">

# Peekbus

A fast, native Azure Service Bus desktop app for Windows, macOS and Linux.

Status: 0.1, the first release. Downloads for Windows, Linux and Macs with Apple silicon are on the [releases page](https://github.com/sevdalone/peekbus/releases). They aren’t signed yet, so your computer warns you the first time.

![Peekbus showing dead letters](docs/workbench.png)

## Build

Needs the .NET SDK version in `global.json`.

```sh
dotnet run --project src/Peekbus
dotnet publish src/Peekbus -c Release -r osx-arm64 -o artifacts/osx-arm64
scripts/bundle-macos.sh
```

The last command makes `artifacts/Peekbus.app` on a Mac. After changing an icon in `design/icon`, run `swift scripts/icons.swift` on a Mac.

Tests: `dotnet run --project tests/Peekbus.UnitTests`, the same for `Peekbus.UiTests`, and `Peekbus.IntegrationTests`, which needs Docker. `scripts/screens.sh` renders every screen to `artifacts/screens`.

See the [manual](docs/MANUAL.md) and [release notes](docs/RELEASE_NOTES.md).

## Principles

- **Fast.** Native binary, cached tree, virtualized lists. Performance budgets are enforced in CI.
- **Intent first.** Say what you want to do; the app finds the place to do it.
- **Safe by default.** Namespaces open read-only. Secrets stay in the OS keychain. No telemetry, and message bodies are never written to disk.

Peekbus is not affiliated with or endorsed by Microsoft.

## License

MIT
