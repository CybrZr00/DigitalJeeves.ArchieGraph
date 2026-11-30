# DigitalJeeves.ArchieGraph (`codegraph`)

A .NET 10 command-line tool that uses Roslyn to build an **implementation map** of a C# repository:
types, files, the edges between them, and the tests that exercise them. The map is written as
canonical JSON (`docs/impl-map.json` by default) and checked against git, so it can be committed
alongside the code and kept current by a pre-commit hook.

## Origin

This project is a straight lift of the `codegraph` tool from the
[jackcess_net10](https://github.com/Ariche2/jackcess_net10) repository. The original code is at
[`tools/codegraph`](https://github.com/Ariche2/jackcess_net10/tree/main/tools/codegraph). That is
why it is still pinned to the Jackcess layout described below.

## Scope

The tool is currently pinned to the Jackcess repository layout. It loads exactly these projects,
relative to the repository root, and fails if any is missing:

| Project | Role |
|---|---|
| `src/Jackcess/Jackcess.csproj` | Source |
| `src/Jackcess.Data/Jackcess.Data.csproj` | Source |
| `tests/Jackcess.Tests/Jackcess.Tests.csproj` | Tests |
| `tests/Jackcess.Data.Tests/Jackcess.Data.Tests.csproj` | Tests |

Only files under `src/` and `tests/` are mapped. Multi-target projects are pinned to one target
framework (`net10.0` by default, change with `--tfm`) so nodes and callers are not duplicated.

## Requirements

- .NET 10 SDK, or Visual Studio with MSBuild for .NET 10. Projects are loaded through
  `MSBuildLocator`, which needs a matching MSBuild installed on the machine that runs the tool.
- `git` on `PATH`. The tool must be run from inside the target repository's work tree. It finds
  the root with `git rev-parse --show-toplevel`.
- The target repository restored (`dotnet restore Jackcess.slnx`) before `emit` or `callers`.

## Build

```powershell
dotnet build DigitalJeeves.ArchieGraph.slnx -c Release
```

## Tests

```powershell
dotnet test DigitalJeeves.ArchieGraph.slnx
```

The test project, `DigitalJeeves.ArchieGraph.Tests`, compiles `ImplMap.cs`, `ManifestCheck.cs`,
`MapQuery.cs` and `GitBlobs.cs` as linked sources. It does not reference the tool, so Roslyn and
MSBuild are never loaded in the test host.

- Unit tests cover the map's canonical form and invariants, the drift check and `query`'s ranking
  and report. They need nothing installed.
- `GitBlobsTests` are tagged `Category=RequiresGit`. They create throwaway repositories under the
  temp directory and need `git` on `PATH`. On a machine without git, run the rest with:

  ```powershell
  dotnet test DigitalJeeves.ArchieGraph.slnx --filter "Category!=RequiresGit"
  ```

Project loading and extraction (`CodeGraphSession`, `RoslynGraph`) and the command-line host
(`Program`) are deliberately not unit tested. Testing them needs a Jackcess-shaped fixture
repository and MSBuild registered once per process, so it belongs in a separate integration
project.

## Usage

Run from anywhere inside the target repository:

```powershell
dotnet run --project <path-to>/DigitalJeeves.ArchieGraph.csproj -c Release -- <command> [options]
```

| Command | What it does |
|---|---|
| `emit [--out docs/impl-map.json] [--tfm net10.0] [--all-edges]` | Loads the projects and writes the map. Refuses if any source file under `src/` or `tests/` is untracked, because the map is built from the git index. |
| `check [--staged \| --head] [--file <path>] [--map <path>]` | Compares the map with the staged index (`--staged`) or `HEAD` (`--head`, the default). |
| `status [--map <path>]` | Compares the map with the working tree and reports how many files it is behind. |
| `query <name> [--limit N] [--map <path>]` | Reports one type or file from the map: declaration, edges and tests. Doesn't use Roslyn and is fast. |
| `callers --symbol <name> [--depth N] [--tfm net10.0] [--no-cache]` | Live Roslyn query for callers of a type or member, with `file:line`. Depth 1 is direct callers only (maximum 8). |

`callers` results are cached under `%TEMP%/codegraph-cache/callers`. The cache key includes every
tracked source file's identity, so editing the code invalidates it. Pass `--no-cache` to bypass it.

### Exit codes

| Code | Meaning |
|---|---|
| `0` | The map matches, or the write succeeded |
| `1` | The map has drifted or is behind |
| `2` | Usage, git or project-load error |

## How freshness is tracked

The map records each source file's **git blob OID**, not a hash of its bytes.
`git hash-object --path` applies the same clean filters and `.gitattributes` normalisation as
`git add`, so a different `core.autocrlf` setting doesn't make every file look changed.

## License

Apache License 2.0. See the header in each source file.
