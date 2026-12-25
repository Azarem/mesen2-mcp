# Mesen2 MCP (deprecated)

> **This repository is no longer maintained. Development continues in [GaiaMesen](https://github.com/GaiaLabsDev/GaiaMesen).**

GaiaMesen carries the same MCP server on top of [MesenCE](https://github.com/nesdev-org/MesenCE), the community-maintained Mesen fork. It keeps every tool name, parameter and result shape from mesen2-mcp 0.6.0, and adds:

- TAS tooling: an editable per-frame input timeline, lag tracking, RAM search and watches, and BizHawk `.bk2` import and export (`tas_*`, `ram_search_*`, `watch_*`).
- A TAS Player in the desktop UI (Tools > Movies > TAS Player).
- One instance folder per host, so several agents can run servers on the same machine without colliding.
- A pytest test layer (`tools/gaiatest`).

## Moving to GaiaMesen

1. Download `GaiaMesen-MCP-<version>-<rid>.zip` from the [GaiaMesen releases](https://github.com/GaiaLabsDev/GaiaMesen/releases) and extract it (the zip holds a `gaiamesen-mcp` folder).
2. Install the [.NET 10 Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) (mesen2-mcp used .NET 8). On Linux and macOS also install SDL2.
3. Point your MCP client at the new `MesenMcpHost.dll`. The server now reports itself as `gaiamesen-mcp`.
4. Results now default to the host's instance folder (`<instance>/results`) instead of `%LOCALAPPDATA%/Mesen2Mcp/results`; pass `--mcp-results-dir=` to keep a fixed folder.

The full list of differences is in GaiaMesen's [MCP_MIGRATION.md](https://github.com/GaiaLabsDev/GaiaMesen/blob/master/MCP_MIGRATION.md), and the tool reference is in [MCP_README.md](https://github.com/GaiaLabsDev/GaiaMesen/blob/master/MCP_README.md).

## This repository

The code and the releases up to [v0.6.0](https://github.com/Azarem/mesen2-mcp/releases/tag/v0.6.0) stay here for reference. Please open new issues and changes in [GaiaMesen](https://github.com/GaiaLabsDev/GaiaMesen).
