using System.Xml.Linq;
using ForgeTrust.AppSurface.Evidence.Coverage;

namespace ForgeTrust.AppSurface.Cli.Tests;

public sealed class CoverageFanInAsyncPairingTests
{
    private const string Root = "/repo";
    private const string SourceType = "Fixture.Owner";
    private const string StateMachine = "Fixture.Owner/<WorkAsync>d__5";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Verified_full_observation_is_shared_without_changing_either_denominator(bool primaryCovered)
    {
        var confirmations = Method();
        var primary = Report(SourceType, "WorkAsync", primaryCovered ? 7 : 0, primaryCovered ? 2 : 0, 2);
        var native = Report(StateMachine, "MoveNext", primaryCovered ? 0 : 5, primaryCovered ? 0 : 2, 2);
        CoverageFanInCompositionInput[] inputs = [new(primary, Root, [confirmations]), new(native, Root, [confirmations])];

        var projected = CoverageAsyncPairing.Project(inputs);
        var composed = CoverageFanInComposer.Compose(projected);
        Assert.All(composed.Descendants("line"), line =>
        {
            Assert.NotEqual("0", line.Attribute("hits")!.Value);
            Assert.Equal("100% (2/2)", Branches(line));
        });
        var primaryPaths = CoverageFanInComposer.NormalizePaths(new XDocument(primary), Root);
        CoverageFanInIndependentVerifier.VerifyComposition(inputs, composed, primaryPaths);
        Assert.Throws<InvalidDataException>(() =>
            CoverageFanInIndependentVerifier.VerifyComposition([(primary, Root), (native, Root)], composed, primaryPaths));

        var previouslyUncovered = primaryCovered ? native : primary;
        Assert.All(previouslyUncovered.Descendants("line"), line => Assert.Equal("0% (0/2)", Branches(line)));
        Assert.Equal("4", composed.Root!.Attribute("branches-valid")!.Value);
        Assert.Equal((primaryCovered ? 2 : 0).ToString(System.Globalization.CultureInfo.InvariantCulture),
            primaryPaths.Root!.Attribute("branches-covered")!.Value);
    }

    [Theory]
    [InlineData("single-report")]
    [InlineData("empty-native-metadata")]
    [InlineData("empty-primary-metadata")]
    public void Incomplete_async_provenance_keeps_original_reports(string shape)
    {
        var method = Method();
        var primary = Report(SourceType, "WorkAsync", 0, 0, 2);
        var native = Report(StateMachine, "MoveNext", 5, 2, 2);
        CoverageFanInCompositionInput[] inputs = shape switch
        {
            "single-report" => [new(primary, Root, [method])],
            "empty-native-metadata" => [new(primary, Root, [method]), new(native, Root, [])],
            _ => [new(primary, Root, []), new(native, Root, [method])]
        };

        var projected = CoverageAsyncPairing.Project(inputs);

        Assert.Equal(inputs.Select(input => (input.Document, input.SourceRoot)), projected);
        Assert.Equal("0", SingleMethodLine(primary).Attribute("hits")!.Value);
        if (inputs.Length == 2)
            Assert.Equal("5", SingleMethodLine(native).Attribute("hits")!.Value);
        VerifyProjection(inputs, projected);
    }

    [Fact]
    public void Duplicate_source_symbols_do_not_authorize_a_promotion()
    {
        var method = Method();
        var primary = Report(SourceType, "WorkAsync", 0, 0, 2);
        var native = Report(StateMachine, "MoveNext", 5, 2, 2);
        CoverageFanInCompositionInput[] originals = [new(primary, Root, [method, method]), new(native, Root, [method])];

        var projected = CoverageAsyncPairing.Project(originals);

        Assert.Equal("0", SingleMethodLine(projected[0].Document).Attribute("hits")!.Value);
        VerifyProjection(originals, projected);

        var promotedPrimary = Report(SourceType, "WorkAsync", 5, 2, 2);
        var forged = CoverageFanInComposer.Compose([(promotedPrimary, Root), (native, Root)]);
        var primaryPaths = CoverageFanInComposer.NormalizePaths(new XDocument(primary), Root);
        Assert.Throws<InvalidDataException>(() =>
            CoverageFanInIndependentVerifier.VerifyComposition(originals, forged, primaryPaths));
    }

    [Fact]
    public void Source_xml_filename_must_match_async_provenance()
    {
        var method = Method();
        var primary = Report(SourceType, "WorkAsync", 0, 0, 2);
        primary.Descendants("class").Single().SetAttributeValue("filename", "src/Other.cs");
        var native = Report(StateMachine, "MoveNext", 5, 2, 2);
        CoverageFanInCompositionInput[] originals = [new(primary, Root, [method]), new(native, Root, [method])];

        var projected = CoverageAsyncPairing.Project(originals);

        Assert.Equal("0", SingleMethodLine(projected[0].Document).Attribute("hits")!.Value);
        VerifyProjection(originals, projected);
    }

    [Theory]
    [InlineData("fingerprint")]
    [InlineData("duplicate-symbol")]
    [InlineData("different-source")]
    [InlineData("no-sequence-point")]
    [InlineData("different-denominator")]
    [InlineData("duplicate-method")]
    [InlineData("duplicate-primary-class")]
    [InlineData("missing-state-machine-class")]
    [InlineData("renamed-source-method")]
    [InlineData("repeated-method-line")]
    [InlineData("missing-method-lines")]
    [InlineData("bad-hit-count")]
    [InlineData("malformed-line-number")]
    [InlineData("inconsistent-branch-flag")]
    [InlineData("different-branch-kind")]
    [InlineData("different-package")]
    [InlineData("missing-symbol")]
    public void Ambiguous_or_different_records_keep_their_original_measurement(string defect)
    {
        var confirmed = Method();
        var primary = Report(SourceType, "WorkAsync", 0, 0, 2);
        var native = Report(StateMachine, "MoveNext", 1, 2, defect == "different-denominator" ? 3 : 2);
        var nativeMethod = native.Descendants("method").Single();
        var primaryClass = primary.Descendants("class").Single();
        switch (defect)
        {
            case "duplicate-method":
                nativeMethod.Parent!.Add(new XElement(nativeMethod));
                break;
            case "duplicate-primary-class":
                primaryClass.Parent!.Add(new XElement(primaryClass));
                break;
            case "missing-state-machine-class":
                nativeMethod.Ancestors("class").Single().SetAttributeValue("name", "Unrelated");
                break;
            case "renamed-source-method":
                primaryClass.Descendants("method").Single().SetAttributeValue("name", "Unrelated");
                break;
            case "repeated-method-line":
                var line = nativeMethod.Descendants("line").Single();
                line.Parent!.Add(new XElement(line));
                break;
            case "missing-method-lines":
                nativeMethod.Element("lines")!.Remove();
                break;
            case "bad-hit-count":
                nativeMethod.Descendants("line").Single().SetAttributeValue("hits", "-1");
                break;
            case "malformed-line-number":
                nativeMethod.Descendants("line").Single().SetAttributeValue("number", "ten");
                break;
            case "inconsistent-branch-flag":
                nativeMethod.Descendants("line").Single().SetAttributeValue("branch", "false");
                break;
            case "different-branch-kind":
                var nonBranch = nativeMethod.Descendants("line").Single();
                nonBranch.SetAttributeValue("branch", "false");
                nonBranch.SetAttributeValue("condition-coverage", null);
                break;
            case "different-package":
                native.Descendants("package").Single().SetAttributeValue("name", "ForeignAssembly");
                break;
        }
        IReadOnlyList<CoverageAsyncMethod> nativeSymbols = defect switch
        {
            "fingerprint" => [confirmed with { Fingerprint = "compiled-other-shape" }],
            "duplicate-symbol" => [confirmed, confirmed],
            "missing-symbol" => [],
            "different-source" => [confirmed with { File = "elsewhere.cs" }],
            _ => [confirmed]
        };
        IReadOnlyList<CoverageAsyncMethod> primarySymbols =
            defect == "no-sequence-point" ? [confirmed with { Lines = [99] }] : [confirmed];

        var projected = CoverageAsyncPairing.Project([new(primary, Root, primarySymbols), new(native, Root, nativeSymbols)]);

        Assert.All(projected[0].Document.Descendants("line"), line => Assert.Equal("0% (0/2)", Branches(line)));
    }

    [Theory]
    [InlineData("src/Fixture.cs", "0")]
    [InlineData("src/Other.cs", "5")]
    [InlineData("src/fixture.cs", "5")]
    public void Generated_class_lookup_requires_a_unique_ordinal_filename_match(string secondFile, string expectedHits)
    {
        var method = Method();
        var primary = Report(SourceType, "WorkAsync", 0, 0, 2);
        var native = Report(StateMachine, "MoveNext", 5, 2, 2);
        var secondClass = Report(StateMachine, "MoveNext", 0, 0, 2).Descendants("class").Single();
        secondClass.SetAttributeValue("filename", secondFile);
        native.Descendants("classes").Single().Add(secondClass);
        CoverageFanInCompositionInput[] originals = [new(primary, Root, [method]), new(native, Root, [method])];

        var projected = CoverageAsyncPairing.Project(originals);

        Assert.Equal(expectedHits, SingleMethodLine(projected[0].Document).Attribute("hits")!.Value);
        Assert.Equal("0", SingleMethodLine(projected[1].Document.Descendants("class").Last()).Attribute("hits")!.Value);
        VerifyProjection(originals, projected);
    }

    [Theory]
    [InlineData("unique")]
    [InlineData("unique-line")]
    [InlineData("ambiguous-symbol")]
    [InlineData("duplicate-owner")]
    [InlineData("ambiguous-class")]
    [InlineData("ambiguous-exact-class")]
    [InlineData("missing-class")]
    public void Flattened_nested_class_requires_a_unique_source_record(string shape)
    {
        var nested = Method() with { SourceType = SourceType + "/Inner" };
        var primary = Report(SourceType, "WorkAsync", 0, 0, 2);
        var native = Report(StateMachine, "MoveNext", 1, 2, 2);
        var primaryClass = primary.Descendants("class").Single();
        if (shape == "ambiguous-class") primaryClass.Parent!.Add(new XElement(primaryClass));
        if (shape == "ambiguous-exact-class")
        {
            var exactClass = new XElement(primaryClass);
            exactClass.SetAttributeValue("name", nested.SourceType);
            primaryClass.Parent!.Add(exactClass, new XElement(exactClass));
        }
        if (shape == "missing-class") primaryClass.SetAttributeValue("name", "Unrelated");
        var unrelated = nested with
        {
            SourceType = SourceType,
            SourceMethod = "OtherAsync",
            StateMachineType = "Fixture.Owner/<OtherAsync>d__1"
        };
        var otherOwner = nested with { SourceType = SourceType + "/Other", StateMachineType = StateMachine + "Other" };
        IReadOnlyList<CoverageAsyncMethod> primarySymbols = shape switch
        {
            "ambiguous-symbol" => [nested, otherOwner],
            "duplicate-owner" => [nested, otherOwner, otherOwner],
            "unique" => [nested, unrelated],
            "unique-line" => [nested, otherOwner with { Lines = [11] }],
            _ => [nested]
        };

        CoverageFanInCompositionInput[] originals = [new(primary, Root, primarySymbols), new(native, Root, [nested])];
        var projected = CoverageAsyncPairing.Project(originals);

        Assert.All(projected[0].Document.Descendants("line"),
            line => Assert.Equal(shape is "unique" or "unique-line" ? "100% (2/2)" : "0% (0/2)", Branches(line)));
        VerifyProjection(originals, projected);
    }

    [Fact]
    public void Branchless_records_share_hits_and_unqualified_native_documents_are_unchanged()
    {
        var method = Method();
        var primary = Report(SourceType, "WorkAsync", 0, 0, 2);
        var native = Report(StateMachine, "MoveNext", 2, 2, 2);
        foreach (var line in primary.Descendants("line").Concat(native.Descendants("line")))
        {
            line.SetAttributeValue("condition-coverage", null);
            line.SetAttributeValue("branch", "false");
        }
        var baseline = Report("Other", "Unrelated", 0, 0, 2);
        var secondNative = new XDocument(native);
        foreach (var line in secondNative.Descendants("line")) line.SetAttributeValue("hits", "3");

        CoverageFanInCompositionInput[] originals =
            [new(primary, Root, [method]), new(baseline, Root, []), new(native, Root, [method]), new(secondNative, Root, [method])];
        var projected = CoverageAsyncPairing.Project(originals);

        Assert.All(projected[0].Document.Descendants("line"), line =>
        {
            Assert.Equal("3", line.Attribute("hits")!.Value);
            Assert.Null(line.Attribute("condition-coverage"));
        });
        Assert.Same(baseline, projected[1].Document);
        Assert.All(primary.Descendants("line"), line => Assert.Equal("0", line.Attribute("hits")!.Value));
        VerifyProjection(originals, projected);
    }

    [Fact]
    public void Class_line_with_a_distinct_condition_observation_is_untouched()
    {
        var method = Method();
        var primary = Report(SourceType, "WorkAsync", 0, 0, 2);
        var native = Report(StateMachine, "MoveNext", 7, 2, 2);
        var nativeClass = native.Descendants("class").Single();
        nativeClass.Element("lines")!.Element("line")!.SetAttributeValue("condition-coverage", "50% (1/2)");

        CoverageFanInCompositionInput[] originals = [new(primary, Root, [method]), new(native, Root, [method])];
        var projected = CoverageAsyncPairing.Project(originals);
        var primaryClass = projected[0].Document.Descendants("class").Single();
        Assert.Equal("0% (0/2)", Branches(SingleClassLine(primaryClass)));
        Assert.Equal("100% (2/2)", Branches(SingleMethodLine(primaryClass)));
        VerifyProjection(originals, projected);
    }

    [Theory]
    [InlineData("source")]
    [InlineData("generated")]
    public void Shared_class_line_is_not_promoted_between_method_records(string sharedSide)
    {
        var method = Method();
        var primary = Report(SourceType, "WorkAsync", 0, 0, 2);
        var native = Report(StateMachine, "MoveNext", 5, 2, 2);
        var sharedClass = sharedSide == "source"
            ? primary.Descendants("class").Single()
            : native.Descendants("class").Single();
        var sharedLine = sharedClass.Element("lines")!.Element("line")!;
        sharedLine.SetAttributeValue("hits", "7");
        sharedLine.SetAttributeValue("condition-coverage", "100% (2/2)");
        sharedClass.Element("methods")!.Add(new XElement("method", new XAttribute("name", "Sibling"),
            new XAttribute("signature", "()"), new XElement("lines",
                new XElement("line", new XAttribute("number", 10), new XAttribute("hits", 7),
                    new XAttribute("branch", "true"), new XAttribute("condition-coverage", "100% (2/2)")))));

        var projected = CoverageAsyncPairing.Project([new(primary, Root, [method]), new(native, Root, [method])]);

        Assert.Equal("0", projected[0].Document.Descendants("method").First().Descendants("line").Single().Attribute("hits")!.Value);
        Assert.Equal("5", projected[1].Document.Descendants("method").First().Descendants("line").Single().Attribute("hits")!.Value);
        Assert.Equal("7", projected[sharedSide == "source" ? 0 : 1].Document.Descendants("method").Last()
            .Descendants("line").Single().Attribute("hits")!.Value);
    }

    [Theory]
    [InlineData("duplicate-lines-container")]
    [InlineData("sibling-owns-line")]
    public void Async_method_line_must_be_the_unique_matching_xml_row(string shape)
    {
        var method = Method();
        var primary = Report(SourceType, "WorkAsync", 0, 0, 2);
        var native = Report(StateMachine, "MoveNext", 5, 2, 2);
        var nativeClass = native.Descendants("class").Single();
        var moveNext = nativeClass.Descendants("method").Single();
        if (shape == "duplicate-lines-container")
        {
            moveNext.Add(new XElement("lines"));
        }
        else
        {
            moveNext.Descendants("line").Single().SetAttributeValue("number", 11);
            nativeClass.Element("methods")!.Add(new XElement("method", new XAttribute("name", "Sibling"),
                new XAttribute("signature", "()"), new XElement("lines",
                    new XElement("line", new XAttribute("number", 10), new XAttribute("hits", 4),
                        new XAttribute("branch", "true"), new XAttribute("condition-coverage", "100% (2/2)")))));
        }
        CoverageFanInCompositionInput[] originals = [new(primary, Root, [method]), new(native, Root, [method])];

        var projected = CoverageAsyncPairing.Project(originals);

        Assert.Equal("0", SingleMethodLine(projected[0].Document).Attribute("hits")!.Value);
        VerifyProjection(originals, projected);
    }

    [Theory]
    [InlineData("source")]
    [InlineData("generated")]
    public void Class_rollup_is_not_promoted_when_its_xml_row_does_not_match(string changedSide)
    {
        var method = Method();
        var primary = Report(SourceType, "WorkAsync", 0, 0, 2);
        var native = Report(StateMachine, "MoveNext", 5, 2, 2);
        var changedClass = changedSide == "source" ? primary.Descendants("class").Single() : native.Descendants("class").Single();
        changedClass.Element("lines")!.Element("line")!.SetAttributeValue("number", 11);
        CoverageFanInCompositionInput[] originals = [new(primary, Root, [method]), new(native, Root, [method])];

        var projected = CoverageAsyncPairing.Project(originals);
        var primaryClassLine = SingleClassLine(projected[0].Document.Descendants("class").Single());

        Assert.Equal("5", SingleMethodLine(projected[0].Document).Attribute("hits")!.Value);
        Assert.Equal("0", primaryClassLine.Attribute("hits")!.Value);
        Assert.Equal("100% (2/2)", Branches(SingleMethodLine(projected[0].Document)));
        Assert.Equal("0% (0/2)", Branches(primaryClassLine));
        VerifyProjection(originals, projected);
    }

    [Theory]
    [InlineData("duplicate-row")]
    [InlineData("duplicate-container")]
    public void Duplicate_class_rollup_rows_do_not_block_a_unique_method_observation(string shape)
    {
        var method = Method();
        var primary = Report(SourceType, "WorkAsync", 0, 0, 2);
        var native = Report(StateMachine, "MoveNext", 5, 2, 2);
        var sourceClass = primary.Descendants("class").Single();
        if (shape == "duplicate-row")
            sourceClass.Elements("lines").Single().Add(new XElement(SingleClassLine(sourceClass)));
        else
            sourceClass.Add(new XElement("lines", new XElement(SingleClassLine(sourceClass))));

        var projected = CoverageAsyncPairing.Project([new(primary, Root, [method]), new(native, Root, [method])]);

        var projectedSourceClass = projected[0].Document.Descendants("class").Single();
        Assert.Equal("5", SingleMethodLine(projectedSourceClass).Attribute("hits")!.Value);
        Assert.All(projectedSourceClass.Elements("lines").Elements("line"),
            line => Assert.Equal("0", line.Attribute("hits")!.Value));
    }

    [Fact]
    public void Full_branch_observation_is_retained_when_another_supplement_is_partial()
    {
        var method = Method();
        var primary = Report(SourceType, "WorkAsync", 0, 0, 2);
        var fullNative = Report(StateMachine, "MoveNext", 5, 2, 2);
        var partialNative = Report(StateMachine, "MoveNext", 7, 1, 2);
        CoverageFanInCompositionInput[] inputs =
        [
            new(primary, Root, [method]),
            new(fullNative, Root, [method]),
            new(partialNative, Root, [method])
        ];

        var projected = CoverageAsyncPairing.Project(inputs);

        var sharedLine = SingleMethodLine(projected[0].Document);
        Assert.Equal("7", sharedLine.Attribute("hits")!.Value);
        Assert.Equal("100% (2/2)", Branches(sharedLine));
    }

    [Theory]
    [InlineData("shared-line")]
    [InlineData("unequal-denominators")]
    [InlineData("partial-branches")]
    [InlineData("different-fingerprint")]
    public void Independent_verifier_rejects_unsupported_promotions(string reason)
    {
        var sourceSymbol = Method();
        var nativeSymbol = reason == "different-fingerprint"
            ? sourceSymbol with { Fingerprint = "other-compilation" } : sourceSymbol;
        var primary = Report(SourceType, "WorkAsync", 0, 0, 2);
        var native = Report(StateMachine, "MoveNext", 5, reason == "partial-branches" ? 1 : 2,
            reason == "unequal-denominators" ? 3 : 2);
        if (reason == "shared-line")
        {
            var method = native.Descendants("method").Single();
            var sibling = new XElement(method);
            sibling.SetAttributeValue("name", "Sibling");
            method.Parent!.Add(sibling);
        }

        CoverageFanInCompositionInput[] originals = [new(primary, Root, [sourceSymbol]), new(native, Root, [nativeSymbol])];
        var primaryPaths = CoverageFanInComposer.NormalizePaths(new XDocument(primary), Root);
        var allowedPrimary = reason == "partial-branches" ? Report(SourceType, "WorkAsync", 5, 0, 2) : primary;
        var allowed = CoverageFanInComposer.Compose([(allowedPrimary, Root), (native, Root)]);
        CoverageFanInIndependentVerifier.VerifyComposition(originals, allowed, primaryPaths);

        // Supply a promoted report directly, with internally consistent totals, without the async projector.
        var unsupportedPrimary = Report(SourceType, "WorkAsync", 5, 2, 2);
        var unsupported = CoverageFanInComposer.Compose([(unsupportedPrimary, Root), (native, Root)]);
        Assert.Throws<InvalidDataException>(() =>
            CoverageFanInIndependentVerifier.VerifyComposition(originals, unsupported, primaryPaths));
    }

    [Theory]
    [InlineData("unparseable-hits")]
    [InlineData("branch-flag-mismatch")]
    public void Independent_verifier_rejects_malformed_async_points(string defect)
    {
        var method = Method();
        var primary = Report(SourceType, "WorkAsync", 0, 0, 2);
        var native = Report(StateMachine, "MoveNext", 5, 2, 2);
        CoverageFanInCompositionInput[] originals = [new(primary, Root, [method]), new(native, Root, [method])];
        var validComposition = CoverageFanInComposer.Compose([(primary, Root), (native, Root)]);
        var primaryPaths = CoverageFanInComposer.NormalizePaths(new XDocument(primary), Root);
        var nativeLine = SingleMethodLine(native);
        if (defect == "unparseable-hits")
            nativeLine.SetAttributeValue("hits", "not-a-count");
        else
            nativeLine.SetAttributeValue("branch", "false");

        var composition = defect == "branch-flag-mismatch"
            ? CoverageFanInComposer.Compose([(Report(SourceType, "WorkAsync", 5, 2, 2), Root), (native, Root)])
            : validComposition;

        Assert.Throws<InvalidDataException>(() =>
            CoverageFanInIndependentVerifier.VerifyComposition(originals, composition, primaryPaths));
    }

    [Fact]
    public void Partial_observations_are_kept_separate_and_shared_class_lines_are_untouched()
    {
        var method = Method();
        var primary = Report(SourceType, "WorkAsync", 0, 0, 2);
        var native = Report(StateMachine, "MoveNext", 7, 1, 2);
        var sharedMethods = primary.Descendants("methods").Single();
        sharedMethods.Add(new XElement(sharedMethods.Element("method")!));
        sharedMethods.Elements("method").Last().SetAttributeValue("name", "Other");

        var projected = CoverageAsyncPairing.Project([new(primary, Root, [method]), new(native, Root, [method])]);
        var primaryClass = projected[0].Document.Descendants("class").Single();
        var primaryMethod = primaryClass.Descendants("method").First();
        Assert.Equal("0", SingleClassLine(primaryClass).Attribute("hits")!.Value);
        Assert.Equal("0", primaryMethod.Descendants("line").Single().Attribute("hits")!.Value);
        Assert.Equal("0% (0/2)", Branches(primaryMethod.Descendants("line").Single()));
        Assert.All(projected[1].Document.Descendants("line"), line => Assert.Equal("50% (1/2)", Branches(line)));
    }

    [Fact]
    public void Unique_line_shares_partial_hits_without_promoting_partial_branches()
    {
        var method = Method();
        var primary = Report(SourceType, "WorkAsync", 0, 0, 2);
        var native = Report(StateMachine, "MoveNext", 7, 1, 2);

        var projected = CoverageAsyncPairing.Project([new(primary, Root, [method]), new(native, Root, [method])]);

        var primaryClass = projected[0].Document.Descendants("class").Single();
        Assert.Equal("7", SingleClassLine(primaryClass).Attribute("hits")!.Value);
        var primaryMethodLine = SingleMethodLine(primaryClass);
        Assert.Equal("7", primaryMethodLine.Attribute("hits")!.Value);
        Assert.Equal("0% (0/2)", Branches(primaryMethodLine));
        Assert.Equal("50% (1/2)", Branches(SingleMethodLine(projected[1].Document)));
    }

    private static void VerifyProjection(IReadOnlyList<CoverageFanInCompositionInput> originals,
        IReadOnlyList<(XDocument Document, string SourceRoot)> projected)
    {
        var primaryPaths = CoverageFanInComposer.NormalizePaths(new XDocument(originals[0].Document), originals[0].SourceRoot);
        CoverageFanInIndependentVerifier.VerifyComposition(originals, CoverageFanInComposer.Compose(projected), primaryPaths);
    }

    private static CoverageAsyncMethod Method() => new("FixtureAssembly", SourceType, "WorkAsync",
        StateMachine, "src/Fixture.cs", [10], "compiled-same-shape");

    private static XElement SingleMethodLine(XContainer reportOrClass) =>
        reportOrClass.Descendants("method").Single().Descendants("line").Single();

    private static XElement SingleClassLine(XElement coverageClass) =>
        coverageClass.Elements("lines").Single().Elements("line").Single();

    private static string Branches(XElement line) => line.Attribute("condition-coverage")!.Value;

    private static XDocument Report(string type, string method, int hits, int covered, int valid)
    {
        XElement Line() => new("line", new XAttribute("number", 10), new XAttribute("hits", hits),
            new XAttribute("branch", "true"), new XAttribute("condition-coverage", $"{100 * covered / valid}% ({covered}/{valid})"));
        var cls = new XElement("class", new XAttribute("name", type), new XAttribute("filename", "src/Fixture.cs"),
            new XElement("methods", new XElement("method", new XAttribute("name", method), new XAttribute("signature", "()"),
                new XElement("lines", Line()))),
            new XElement("lines", Line()));
        return new XDocument(new XElement("coverage", new XAttribute("lines-valid", 1),
            new XAttribute("lines-covered", hits > 0 ? 1 : 0), new XAttribute("branches-valid", valid),
            new XAttribute("branches-covered", covered),
            new XElement("packages", new XElement("package", new XAttribute("name", "FixtureAssembly"), new XElement("classes", cls)))));
    }
}
