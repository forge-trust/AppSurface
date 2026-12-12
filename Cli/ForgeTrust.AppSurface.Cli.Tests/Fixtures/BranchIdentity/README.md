# Branch identity fixtures

These reports are real Coverlet collector 10.0.1 output for [`Arms.cs.txt`](Arms.cs.txt). [`CoverageFanInBranchIdentityTests`](../../CoverageFanInBranchIdentityTests.cs) uses them to pin how the package-owned ReportGenerator 5.5.10 merge combines branch coverage from separate runs. The [single coverage profile design](../../../../docs/designs/coverage-single-profile.md) explains why that decides the fan-in merge input format.

| Run | Test body | Branch arms taken |
| --- | --- | --- |
| `true-arm` | `Pick(true)`, `Both(true, true)`, `await PickAsync(true)` | true arm of every branch |
| `true-arm-repeat` | the same test in a second, separate run | true arm again |
| `false-arm` | `Pick(false)`, `Both(false, false)`, `await PickAsync(false)` | false arm of every branch |

Each run was collected once with `Format=opencover,cobertura`, so both files of a run describe the same execution. Files are named `<run>.<format>.fixture.xml`: the repository's `.gitignore` ignores `*.cobertura.xml` as generated coverage output, so the collector's own file names would never be committed.

- **OpenCover** records one `BranchPoint` per arm (`path`, `ordinal`, `offsetend`). Merging opposite-arm runs gives full branch coverage.
- **Cobertura** records one `condition` per branch site with a percentage, not which arm ran. The true-arm and false-arm files are identical at every branch, so no merge can recover the union.

## Placeholders

The source paths are replaced with placeholders so the fixtures are machine-independent. The test substitutes a temporary copy of `Arms.cs.txt` at run time.

- OpenCover: `fullPath="{{SOURCE_FILE}}"`.
- Cobertura: `<source>{{SOURCE_ROOT}}</source>` with `filename="src/Fixture/Arms.cs"`.

## Regenerating

Create a class library containing `Arms.cs.txt` as `src/Fixture/Arms.cs` and an xUnit project with two tests, `TrueArms` and `FalseArms`, matching the table. Reference `coverlet.collector` 10.0.1 and run each selection separately:

```bash
dotnet test tests/Fixture.Tests --filter "FullyQualifiedName~TrueArms" --collect:"XPlat Code Coverage;Format=opencover,cobertura" --results-directory out/true-arm
```

Repeat for `true-arm-repeat` (`TrueArms` again) and `false-arm` (`FalseArms`), then rename the files to the `.fixture.xml` names and replace the absolute source paths with the placeholders above. Line numbers in the test refer to `Arms.cs.txt`; keep its layout unchanged.
