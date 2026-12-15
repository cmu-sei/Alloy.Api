# Alloy API tests

See [docs/Testing.md](../docs/Testing.md) for how to run the suite (Docker required), how the harness is
built, and what is particular to Alloy. The harness shared by the Crucible APIs is the
`Crucible.Common.Testing` package; `Support/` holds what is Alloy's own.

From the repository root:

```sh
dotnet test Alloy.Api.Tests
```
