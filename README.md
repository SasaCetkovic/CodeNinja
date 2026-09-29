# CodeNinja

CodeNinja is a CLI coding agent built for .NET 10.

## Prerequisites

- .NET 10 runtime / SDK
- Linux or macOS (Windows supported via WSL)
- ripgrep (`rg`) >= 15
- `git`
- `bash`

## Installation

Install as a global .NET tool:

```bash
dotnet tool install -g codeninja
```

Or install from a local package source:

```bash
dotnet tool install -g codeninja --add-source ./nupkg
```

## Usage

Check version:

```bash
codeninja --version
```
