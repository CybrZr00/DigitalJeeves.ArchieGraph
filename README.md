# DigitalJeeves.ArchieGraph (`codegraph`)

A .NET command-line tool that uses Roslyn to build an **implementation map** of a C# repository:
types, files, the edges between them, and the tests that exercise them. The map is written as
canonical JSON (`docs/impl-map.json` by default) and checked against git, so it can be committed
alongside the code and kept current by a pre-commit hook.

Nothing about the repository layout is hardcoded. The tool reads the repository through git and the
`.csproj` files, works out which projects are source and which are tests, and maps the C# files it
tracks. The same binary works on a flat single-project repository, a `src/` + `tests/` repository and
a monorepo with several solutions. An optional `codegraph.json` at the repository root overrides
what discovery works out.

The repository also holds **Docs Studio**, a Windows app that turns a scan into a draft development
document with diagrams, ready to edit and export.

## Docs Studio

```powershell
dotnet run --project DigitalJeeves.ArchieGraph.DocsStudio -c Release
```

1. **Open a repository.** It is scanned straight away with the bundled tool, which takes a couple of
   minutes on a large solution. If it has configuration files in a `codegraph/` folder (see
   `codegraph.json` below), choose one and press Scan, so a monorepo can be documented one
   application at a time.
2. **Write.** Each section arrives with generated content, statements to keep, reword or drop, and
   questions to answer. "Next to do" jumps to the next section with something outstanding.
3. **Choose diagrams.** The Flows tab picks which data flows are drawn. The Graph tab shows what
   surrounds any type and adds class diagrams to the document.
4. **Export** to a single HTML page, a PDF or Markdown.

The document covers:

| Section | Generated from |
|---|---|
| Purpose and scope | Project kinds, routes, background services and what the code reaches |
| What is in the code | Project files |
| Requirements (drafts) | Routes, page actions, background services, and tests named as sentences |
| Assumptions and constraints (drafts) | Target frameworks, packages and outside calls |
| Architecture | Project and namespace dependencies; large solutions are grouped and then opened up |
| Ways in | HTTP routes, startup, background tasks, pages, hubs and message handlers |
| How data flows | For each chosen entry point: a data-flow diagram, sequence diagrams and numbered steps |
| Data and outside systems | Calls to databases, HTTP services, files, email, caches and queues |
| Key types | Class diagrams of the most used types and any you add |
| Testing | Which types with behaviour a test names, and the most used ones none does |
| Risks and code health | Dependency loops, heavily used types, apparently unused types, compile errors |
| Glossary (drafts) | Names and XML documentation of the main types |

Everything you write or decide is saved in `docs/docstudio.json` in the scanned repository. Commit it
and a later scan, or a colleague, picks up where you left off. The scan itself goes to `.codegraph/`,
which ignores itself.

What the diagrams can't see: a call through an interface is followed only when exactly one non-test
class implements it; calls made by reflection, events or dependency injection at run time don't
appear; and a generated statement is an inference from code, not an agreed requirement.

To produce a document without using the window, for example in a build:

```powershell
DocsStudio.exe --repo <folder> --scan --export docs/design.pdf --log docs-studio.log --exit
```

Add `--config <repository-relative file>` to scan under a configuration, and repeat `--export` for
more formats. The exit code is 0 on success. The app needs Windows, the .NET 10 desktop runtime, the
.NET 10 SDK for scanning, and the Microsoft Edge WebView2 runtime (part of Windows 11).

## How projects are discovered

1. **Find.** Every tracked `*.csproj` is a candidate. `git ls-files` is used, so `.gitignore` is
   respected and `bin/` and `obj/` are skipped automatically; a project that exists only as a build
   artifact is never loaded. If exactly one `.sln` or `.slnx` sits at the repository root, the
   candidates are narrowed to the projects it lists - any tracked project it omits is reported and
   not loaded. With zero or several root solutions every tracked project is used, because there is
   no defensible way to choose between them.
2. **Classify.** A project is a **test project** if, in this order: a `testProjects` glob in
   `codegraph.json` names it; its `.csproj` sets `IsTestProject` to true; it has a
   `PackageReference` to `Microsoft.NET.Test.Sdk`, `xunit*`, `NUnit*` or `MSTest*`; or its name ends
   in `.Tests` or `.Test`. Everything else is **source**. The evidence used for each project is
   printed by `--list-projects`.
3. **Scope.** The map follows every tracked `*.cs` file plus the project and build files whose
   contents change what the map should contain (`*.csproj`, `*.sln`, `*.slnx`,
   `Directory.Build.props`, `Directory.Packages.props`), minus anything an `exclude` glob covers.
   Project files appear in the drift check but never become graph nodes.

A multi-target project is loaded once, under one target framework: the one named by `--tfm` (or by
`tfm` in the configuration), and otherwise the highest framework that project targets. Two projects
with the same file name in different directories stay separate.

A project that fails to load is reported as a warning and the others still load. `emit` then refuses
to write a map if what loaded doesn't compile.

## Requirements

- .NET 10 SDK, or Visual Studio with MSBuild for .NET 10. Projects are loaded through
  `MSBuildLocator`, which needs a matching MSBuild installed on the machine that runs the tool.
- The Roslyn packages the tool references (5.12.0) must be at least as new as the compiler in the SDK
  that loads your projects. An older Roslyn cannot load that SDK's source generators, so Razor
  projects, among others, are reported as not compiling. When a newer SDK appears, raise the
  `Microsoft.CodeAnalysis.*` versions in the `.csproj`.
- `git` on `PATH`. The tool must be run from inside the target repository's work tree. It finds
  the root with `git rev-parse --show-toplevel`.
- A restored repository is **not** required: if a discovered project has no
  `obj/project.assets.json`, the tool prints which projects are missing assets and runs
  `dotnet restore` for them one project at a time, then loads them. If any of those restores fails,
  the run stops and lists every project that failed. Pass `--no-restore` to turn restoring off and
  get an error naming the same projects and both remedies instead.
- A WPF project whose XAML names a type from another project in the repository (for example in
  `x:Static`) loads only once that project has been built in the Release configuration. Until then
  its `InitializeComponent` and named elements are reported as missing.

## Build

```powershell
dotnet build DigitalJeeves.ArchieGraph.slnx -c Release
```

## Tests

```powershell
dotnet test DigitalJeeves.ArchieGraph.slnx
```

The test project, `DigitalJeeves.ArchieGraph.Tests`, compiles `ImplMap.cs`, `ManifestCheck.cs`,
`MapQuery.cs`, `GitBlobs.cs`, `GitProcess.cs`, `SourceScope.cs`, `ProjectDiscovery.cs` and
`TargetFrameworkName.cs` as linked sources. Those four new files hold no Roslyn, so discovery, the
scope rules, the git plumbing and the target-framework ordering can be tested against real
throwaway repositories. The test project never references the tool, so Roslyn and MSBuild are never
loaded in the test host.

- Unit tests cover the map's canonical form and invariants, the drift check, `query`'s ranking and
  report, configuration parsing and glob matching. They need nothing installed.
- The tests tagged `Category=RequiresGit` (`GitBlobsTests`, `GitProcessTests`, `SourceScopeTests`,
  `ProjectDiscoveryTests` and the integration test) create throwaway repositories under the temp
  directory and need `git` on `PATH`. On a machine without git, run the rest with:

  ```powershell
  dotnet test DigitalJeeves.ArchieGraph.slnx --filter "Category!=RequiresGit"
  ```

`DigitalJeeves.ArchieGraph.Docs.Tests` covers the documentation library behind Docs Studio:
diagrams and their escaping, drafting, saved choices, exports and the process runner. The WPF window
has no automated tests; run `DocsStudio.exe` with `--export` to check it end to end.

Project loading and extraction (`CodeGraphSession`, `RoslynGraph`, `FactsExtractor`) and the
command-line host (`Program`) are not unit tested, because they need a real repository and MSBuild.
The separate `DigitalJeeves.ArchieGraph.IntegrationTests` project covers the main paths: it builds
the tool, runs it as its own process against small unrestored repositories, and checks the map's
edges, the callers it finds and the facts it records. It takes around half a minute; skip it with
`--filter "Category!=Integration"`.

## Install as a tool

The project packs as a .NET tool with the command `codegraph`. Pack it, then push the package to a
feed your repositories can reach (a folder share works):

```powershell
dotnet pack DigitalJeeves.ArchieGraph.csproj
```

```powershell
dotnet nuget push bin/Release/DigitalJeeves.ArchieGraph.1.3.0.nupkg --source <feed>
```

At the root of each repository you want to map, create a tool manifest if the root has none, then
install into it:

```powershell
dotnet new tool-manifest
```

```powershell
dotnet tool install DigitalJeeves.ArchieGraph
```

Add `--add-source <feed>` to the install if the repository's `NuGet.config` doesn't list the feed.
Commit the `dotnet-tools.json` the SDK creates (older SDKs put it in `.config/`). After a fresh
clone, `dotnet tool restore` fetches the tool. A subfolder with its own manifest marked `isRoot`
hides the one at the root, so run the tool from outside such folders.

To release a change, raise `Version` in `DigitalJeeves.ArchieGraph.csproj`, pack and push again,
then run `dotnet tool update DigitalJeeves.ArchieGraph` in each repository. NuGet keeps the first
copy of a version it downloads, so a rebuilt package with the same number is ignored. The tool needs
the .NET 10 runtime.

## Usage

Run from anywhere inside the target repository. With the tool installed:

```powershell
dotnet tool run codegraph -- <command> [options]
```

Or from a source checkout:

```powershell
dotnet run --project <path-to>/DigitalJeeves.ArchieGraph.csproj -c Release -- <command> [options]
```

| Command | What it does |
|---|---|
| `emit [--out <path>] [--tfm <moniker>] [--all-edges] [--no-restore]` | Discovers and loads the projects and writes the map. Refuses if a source file the map tracks is untracked, because the map is built from the git index. |
| `check [--staged \| --head] [--file <path>] [--map <path>]` | Compares the map with the staged index (`--staged`) or `HEAD` (`--head`, the default). |
| `status [--map <path>]` | Compares the map with the working tree and reports how many files it is behind. |
| `query <name> [--limit N] [--map <path>]` | Reports one type or file from the map: declaration, edges and tests. Doesn't use Roslyn and is fast. |
| `callers --symbol <name> [--depth N] [--tfm <moniker>] [--no-cache] [--no-restore]` | Live Roslyn query for callers of a type or member, with `file:line`. Depth 1 is direct callers only (maximum 8). |
| `facts [--out <path>] [--map-out <path>] [--tfm <moniker>] [--no-restore]` | Writes what Docs Studio needs beyond the map (summaries, entry points, the calls each method makes and what they reach) to `.codegraph/facts.json`. `--map-out`, which must be under `.codegraph/`, writes a map from the same load. Compile errors and untracked files are recorded rather than refused. |
| `--list-projects [--config <path>]` | Prints what discovery found, without loading anything. |

Common options:

| Option | Meaning |
|---|---|
| `--config <path>` | Read a configuration file other than `codegraph.json`. The default file is optional; a named file that exists nowhere is an error. |
| `--tfm <moniker>` | Prefer this target framework for multi-target projects. The default is per project: the highest framework it targets. |
| `--no-restore` | Do not restore projects that have no `obj/project.assets.json`. |

`--out`, `--map` and `--config` must point inside the repository; a value that resolves outside it
is refused and nothing is read or written.

### Seeing what will be loaded

`--list-projects` is the zero-setup sanity check. It prints the resolved scope, the root solutions
considered, every project with its role and the evidence for that role, the projects left out, any
warnings, then exits 0 without loading a project or locating MSBuild:

```text
codegraph: scope
  config:       codegraph.json (optional)
  map:          docs/impl-map.json
  tfm:          (auto: the highest each project targets)
  exclude:      (none)
  include:      (none)
  testProjects: (none)
  config hash:  e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855

codegraph: root solutions
  DigitalJeeves.ArchieGraph.slnx

codegraph: 6 project(s) to load
  test   DigitalJeeves.ArchieGraph.Docs.Tests/DigitalJeeves.ArchieGraph.Docs.Tests.csproj  (PackageReference Microsoft.NET.Test.Sdk)
  source DigitalJeeves.ArchieGraph.Docs/DigitalJeeves.ArchieGraph.Docs.csproj  (no test evidence)
  source DigitalJeeves.ArchieGraph.DocsStudio/DigitalJeeves.ArchieGraph.DocsStudio.csproj  (no test evidence)
  test   DigitalJeeves.ArchieGraph.IntegrationTests/DigitalJeeves.ArchieGraph.IntegrationTests.csproj  (PackageReference Microsoft.NET.Test.Sdk)
  test   DigitalJeeves.ArchieGraph.Tests/DigitalJeeves.ArchieGraph.Tests.csproj  (PackageReference Microsoft.NET.Test.Sdk)
  source DigitalJeeves.ArchieGraph.csproj  (no test evidence)
```

`config` says where the scope came from (`codegraph.json` when it is optional and absent, or the
`--config` path you named), and the hash changes as soon as the contents do. The sample above is
this repository's own output: no configuration file exists here.

## `codegraph.json`

Discovery needs no configuration. When it guesses wrong, add `codegraph.json` at the repository
root (or name a different file with `--config`). Every key is optional:

| Key | Type | Meaning |
|---|---|---|
| `exclude` | string array of globs | Repository-relative paths that are not part of the map. An excluded directory is neither mapped, nor drift, nor loaded as a project. |
| `include` | string array of globs | Narrows project discovery to projects matching at least one glob. An `exclude` glob wins over an `include` glob. |
| `testProjects` | string array of globs | Forces matching projects to be test projects, for a test project that has neither a test SDK package reference nor a `.Tests` suffix. |
| `tfm` | string | The target framework to prefer, as `--tfm` would name it. Omit it to let each project pick its highest. |
| `map` | string | The map path, as `--map` would name it. Defaults to `docs/impl-map.json`. |

Keys are read case-insensitively, comments and trailing commas are allowed, and an unknown key is an
error rather than something to ignore - `"excludes"` silently doing nothing would leave you certain a
directory was out of scope when it was not.

Glob syntax, matched ordinally on slash-separated repository-relative paths (so `Src/` and `src/`
are different directories):

| Pattern | Matches |
|---|---|
| `*` | Any run of characters except `/` |
| `**` | Any run including `/`; `**/` also matches zero directories |
| `?` | One character except `/` |
| `samples/` | The `samples/` directory and everything under it |

A bad glob is refused with a message naming it: empty, rooted (`/src`), containing a backslash,
containing `//`, or containing a `..` segment. So is a blank `tfm`, a rooted or `..`-containing
`map`, a value of the wrong JSON type, and a file larger than 64 KiB. The configuration is read from
the working tree, then the index, then `HEAD`, so `check --staged` and `check --head` apply the same
scope as `emit`.

### A flat single-project repository

`src/Calculator/Calculator.csproj` is source, `Calculator.Tests.csproj` sits next to it. Discovery
already gets this right, so the file may only be needed to move the map:

```json
{
  "map": "docs/graph.json"
}
```

### A monorepo with samples

`src/**` holds the real projects, `samples/**` and `tools/**` hold things the map should ignore:

```json
{
  "exclude": ["samples/", "tools/scratch/*.cs"],
  "include": ["src/**/*.csproj"]
}
```

### A forced test project

The test project is called `EndToEnd` and uses a custom test harness, so no heuristic recognises it:

```json
{
  "testProjects": ["test/EndToEnd/EndToEnd.csproj"]
}
```

Its types then stop appearing as call targets and its `[Test]`, `[Fact]` and `[TestMethod]` methods
are recorded as tests.

## What the map contains

- A **type node** for every type declared in a source project, with its declaring file, line and
  visibility.
- A **file node** for every tracked C# file in scope.
- An **edge** per referenced type, distinct, either cross-file (the default) or all edges
  (`--all-edges`).
- A **test** per xunit `[Fact]`/`[Theory]`, NUnit `[Test]`/`[TestCase*]` or MSTest
  `[TestMethod*]`/`[DataTestMethod]` method in a test project, listing the source types its body
  names. Hints, not coverage.

### Libraries consumed as packages

If one project uses another of your libraries through a `PackageReference`, load both: the library's
project has to be among those discovery selects (check any `include` globs). References to the
packaged types are then recorded against the library's source, and `callers` follows them too. Types
are matched by assembly name and full type name. What the map describes is the source in your working
tree, which can be ahead of the package version a consumer references; a type or member that no
longer exists in the source is not linked. Only C# libraries are mapped.

Output is deterministic: two emits over the same tree are byte-identical.

`callers` results are cached under `%TEMP%/codegraph-cache/callers`. The cache key includes the tool
version, the configuration hash, the discovered projects, the requested framework and every tracked
source file's identity, so upgrading the tool or editing the code or the configuration invalidates it.
Pass `--no-cache` to bypass it.

### Exit codes

| Code | Meaning |
|---|---|
| `0` | The map matches, or the write succeeded |
| `1` | The map has drifted or is behind |
| `2` | Usage, git, configuration or project-load error |

## How freshness is tracked

The map records each source file's **git blob OID**, not a hash of its bytes.
`git hash-object --path` applies the same clean filters and `.gitattributes` normalisation as
`git add`, so a different `core.autocrlf` setting doesn't make every file look changed. Adding or
editing a project file is drift for the same reason: it changes what the map should contain.

## Trust boundary

Loading a project means running its MSBuild imports, which can execute arbitrary code. Only run the
tool on repositories you trust. Discovery narrows what is loadable to projects git tracks inside the
checkout, and drops a solution entry that leaves the repository or names an untracked project, but
it cannot make an untrusted `.csproj` safe.

## License

Apache License 2.0. See the header in each source file.

Docs Studio and its exports include [Mermaid](https://github.com/mermaid-js/mermaid), which is under
the MIT licence; see `DigitalJeeves.ArchieGraph.Docs/ThirdParty/mermaid/NOTICE.md`. The licence is
copied to `licences/` beside the app, and goes into any exported page that embeds the script.
