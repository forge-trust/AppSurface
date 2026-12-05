using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ForgeTrust.AppSurface.Core;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Compares filesystem construction occurrences in two pinned repository snapshots.</summary>
internal static partial class PathPolicyVerifier
{
    /// <summary>Runs the same committed comparison for an event or a local target ref.</summary>
    internal static async Task<int> RunAsync(IReadOnlyDictionary<string, string> options, CancellationToken cancellationToken)
    {
        string[] allowed = ["--operation", "--repository", "--base", "--event-file", "--event-name", "--dotnet"];
        if (options.Keys.Except(allowed, StringComparer.Ordinal).Any())
            throw new ArgumentException("Unsupported path-policy option. Run the validator with --help.");
        if (!options.TryGetValue("--repository", out var repositoryOption) || string.IsNullOrWhiteSpace(repositoryOption))
            throw new ArgumentException("Path policy requires --repository <checkout>.");
        var repository = Path.GetFullPath(repositoryOption);
        var target = options.GetValueOrDefault("--base");
        var eventFile = options.GetValueOrDefault("--event-file");
        var eventName = options.GetValueOrDefault("--event-name");
        if ((target is null && (eventFile is null || eventName != "pull_request")) ||
            (target is not null && (eventFile is not null || eventName is not null)))
            throw new ArgumentException("Choose --base <target-ref> or --event-file <event.json> --event-name pull_request.");

        var dotnet = LocalEvidenceWorkflow.ResolveDotnet(options.GetValueOrDefault("--dotnet"));
        var git = new RepositoryGitChanges();
        RepositoryChangeSet range;
        try
        {
            range = target is not null
                ? await git.CollectCommittedPathPolicyAsync(repository, target, cancellationToken)
                : await git.CollectPullRequestPathPolicyAsync(repository, Path.GetFullPath(eventFile!), cancellationToken);
        }
        catch (InvalidOperationException exception)
        {
            throw new InvalidOperationException("Could not verify the PR merge base and head. Fetch the target ref and required Git history. " + exception.Message, exception);
        }

        Console.WriteLine($"C# path policy: {range.BaseCommit}..{range.HeadCommit}");
        var headFiles = await RepositoryGitChanges.ReadPathPolicyTreeAsync(repository, range.HeadCommit, cancellationToken);
        var baseFiles = range.HeadCommit == range.BaseCommit ? headFiles
            : await RepositoryGitChanges.ReadPathPolicyTreeAsync(repository, range.BaseCommit, cancellationToken);
        var exceptions = PathPolicyExceptions.Parse(await RepositoryGitChanges.ReadPathPolicyBlobAsync(
            repository, range.HeadCommit, PathPolicyExceptions.RepositoryPath, cancellationToken));

        var renamed = range.Paths.Where(path => path.Kind == "renamed" && path.PreviousPath is not null)
            .ToDictionary(path => path.Path, path => path.PreviousPath!, StringComparer.Ordinal);
        var added = range.Paths.Where(path => path.Kind is "added" or "copied")
            .Select(path => path.Path).ToHashSet(StringComparer.Ordinal);
        var directlyChangedSources = range.Paths.Select(path => path.Path)
            .Where(path => IsSource(path) && headFiles.ContainsKey(path)).ToArray();
        var requiredPaths = directlyChangedSources.Concat(exceptions.Entries.Select(entry => entry.Path))
            .ToHashSet(StringComparer.Ordinal);
        var (discoveredSources, changedOwners) = await ExpandAffectedSourcesAsync(
            repository, range, headFiles, baseFiles, cancellationToken);
        var pathsToCompare = directlyChangedSources.Concat(discoveredSources).ToHashSet(StringComparer.Ordinal);
        var headOwners = changedOwners.Where(headFiles.ContainsKey).ToHashSet(StringComparer.Ordinal);
        var afterPaths = pathsToCompare.Concat(requiredPaths)
            .Distinct(StringComparer.Ordinal).ToArray();

        foreach (var path in requiredPaths)
            if (!headFiles.ContainsKey(path) || !IsSource(path))
                throw new InvalidOperationException($"Path policy exception refers to a missing C# source '{path}'.");

        if (afterPaths.Length == 0 && headOwners.Count == 0)
        {
            await VerifyHeadAsync(repository, range.HeadCommit, cancellationToken);
            Console.WriteLine("C# path policy passed with no affected source or exception entries.");
            return 0;
        }

        var temporary = Directory.CreateTempSubdirectory("appsurface-path-policy-");
        try
        {
            // The SDK and its children must agree on absolute paths even when the OS temp
            // root has a symbolic-link ancestor, as it does on macOS.
            var scratch = PhysicalDirectory(temporary);
            var headRoot = PathUtils.PathUnder(scratch, "head");
            var headArtifacts = Directory.CreateDirectory(PathUtils.PathUnder(scratch, "head-context")).FullName;
            await RepositoryGitChanges.MaterializePathPolicyTreeAsync(repository, range.HeadCommit, headFiles,
                headRoot, scratch, cancellationToken);
            var head = await ScanAsync(headRoot, afterPaths, requiredPaths, headOwners, dotnet, headArtifacts, cancellationToken);
            // A changed owner can rebind a linked source that was also requested to validate an exception.
            pathsToCompare.UnionWith(head.Where(item => headOwners.Contains(item.Owner.EntryPath))
                .Select(item => item.Path).Where(headFiles.ContainsKey));
            // Pairing only needs base contexts for files with head findings to account for.
            var beforePaths = head.Select(item => item.Path)
                .Where(path => pathsToCompare.Contains(path) && !added.Contains(path))
                .Select(path => renamed.GetValueOrDefault(path, path))
                .Where(path => IsSource(path) && baseFiles.ContainsKey(path))
                .Distinct(StringComparer.Ordinal).ToArray();

            var before = new List<Occurrence>();
            if (beforePaths.Length > 0 && range.BaseCommit != range.HeadCommit)
            {
                var baseRoot = PathUtils.PathUnder(scratch, "base");
                var baseArtifacts = Directory.CreateDirectory(PathUtils.PathUnder(scratch, "base-context")).FullName;
                await RepositoryGitChanges.MaterializePathPolicyTreeAsync(repository, range.BaseCommit, baseFiles,
                    baseRoot, scratch, cancellationToken);
                before = await ScanAsync(baseRoot, beforePaths, [], [], dotnet, baseArtifacts, cancellationToken);
            }

            await VerifyHeadAsync(repository, range.HeadCommit, cancellationToken);

            var approved = ValidateExceptions(exceptions, head);
            var baseByPath = before.ToLookup(item => item.Path, StringComparer.Ordinal);
            var violations = new List<Occurrence>();
            foreach (var file in head.Where(item => pathsToCompare.Contains(item.Path)).GroupBy(item => item.Path, StringComparer.Ordinal))
            {
                var oldName = renamed.GetValueOrDefault(file.Key, file.Key);
                var old = added.Contains(file.Key) ? [] : baseByPath[oldName].ToArray();
                HashSet<Occurrence> matching = old.Length == 0
                    ? []
                    : await PairAsync(repository, range, oldName, file.Key, old, file.ToArray(), renamed,
                        baseFiles[oldName].ObjectId == headFiles[file.Key].ObjectId, cancellationToken);
                violations.AddRange(file.Where(item => !matching.Contains(item) && !approved.Contains(item.BoundPosition)));
            }

            WriteViolations(violations);

            if (violations.Count > 0) return 1;
            Console.WriteLine("C# path policy passed.");
            return 0;
        }
        finally
        {
            temporary.Delete(recursive: true);
        }
    }

    private static void WriteViolations(IReadOnlyCollection<Occurrence> violations)
    {
        foreach (var group in violations.GroupBy(item => (item.Position, item.ExceptionKey))
            .OrderBy(group => group.Key.Position.Path, StringComparer.Ordinal).ThenBy(group => group.Key.Position.Start)
            .ThenBy(group => group.Key.Position.Rule, StringComparer.Ordinal).ThenBy(group => group.Key.Position.SinkStart)
            .ThenBy(group => group.Key.ExceptionKey, StringComparer.Ordinal))
        {
            var finding = group.First();
            var guidance = group.GroupBy(Recommendation, StringComparer.Ordinal)
                .OrderBy(recommendation => recommendation.Key, StringComparer.Ordinal).ToArray();
            var header = $"Path policy: {SafeText(finding.Path)}:{finding.Line}:{finding.Column}: {SafeText(finding.Rule)}.";
            var related = finding.SinkLine is { } sinkLine ? $" Filesystem path argument at line {sinkLine}." : "";
            if (guidance.Length == 1)
            {
                var advice = guidance[0];
                Console.Error.WriteLine($"{header} {SafeText(advice.Key)}{related} Owner: {OwnerLabels(advice)}.");
            }
            else
            {
                Console.Error.WriteLine(header + related);
                foreach (var advice in guidance)
                    Console.Error.WriteLine($"  {SafeText(advice.Key)} Owner: {OwnerLabels(advice)}.");
            }
            Console.Error.WriteLine($"  For an intentional platform exception, use key {SafeText(finding.ExceptionKey)} " +
                $"and category {SafeText(finding.Rule)} in {PathPolicyExceptions.RepositoryPath}.");
        }
    }

    /// <summary>Keeps user-controlled diagnostic text on one ordinary output line.</summary>
    internal static string SafeText(string text) =>
        string.Concat(text.Take(1200).Select(character => char.IsControl(character) || character is '\u2028' or '\u2029' ? ' ' : character));

    private static bool IsSource(string path) => path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);

    private static string PhysicalDirectory(DirectoryInfo directory)
    {
        // Windows link resolution cannot query the volume root itself.
        if (directory.Parent is not { } parent)
            return directory.FullName;

        if (directory.ResolveLinkTarget(returnFinalTarget: true) is DirectoryInfo target)
            return PhysicalDirectory(target);
        return PathUtils.PathUnder(PhysicalDirectory(parent), directory.Name);
    }

    private static async Task VerifyHeadAsync(string repository, string head, CancellationToken cancellationToken)
    {
        var current = await RepositoryGitChanges.ReadIdentityAsync(repository, cancellationToken, "--no-replace-objects",
            "rev-parse", "--verify", "HEAD^{commit}");
        if (!string.Equals(current, head, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Checked-out HEAD changed while the path policy was running. Rerun from the new head.");
    }

    private static async Task<(HashSet<string> Sources, HashSet<string> Owners)> ExpandAffectedSourcesAsync(
        string repository, RepositoryChangeSet range,
        IReadOnlyDictionary<string, RepositoryTreeBlob> headFiles, IReadOnlyDictionary<string, RepositoryTreeBlob> baseFiles,
        CancellationToken cancellationToken)
    {
        var sources = new HashSet<string>(StringComparer.Ordinal);
        var owners = new HashSet<string>(StringComparer.Ordinal);
        var changed = range.Paths.SelectMany(change => change.PreviousPath is { } previous
            ? new[] { change.Path, previous } : new[] { change.Path }).Distinct(StringComparer.Ordinal);
        foreach (var path in changed)
        {
            var fileName = Path.GetFileName(path);
            var extension = Path.GetExtension(path);
            var directoryBuildInput = fileName is "Directory.Build.props" or "Directory.Build.targets" or "Directory.Packages.props";
            if (extension == ".csproj") owners.Add(path);
            if (IsRepositoryWideCompilerInput(path, extension, directoryBuildInput))
            {
                sources.UnionWith(headFiles.Keys.Where(IsSource));
                continue;
            }
            if (directoryBuildInput || fileName is "global.json" or ".editorconfig"
                || extension is ".csproj" or ".slnx" or ".sln"
                || fileName.Equals("nuget.config", StringComparison.OrdinalIgnoreCase)
                || fileName == "packages.lock.json")
            {
                var separator = path.LastIndexOf('/');
                var prefix = separator < 0 ? "" : path[..(separator + 1)];
                var scopedFiles = headFiles.Keys.Where(candidate => candidate.StartsWith(prefix, StringComparison.Ordinal));
                sources.UnionWith(scopedFiles.Where(IsSource));
                // Directory build inputs also affect linked sources and includes outside their owners' directories.
                if (directoryBuildInput)
                    owners.UnionWith(scopedFiles.Where(candidate => IsSource(candidate)
                        || candidate.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)));
                continue;
            }

            if (!IsSource(path)) continue;
            var before = baseFiles.ContainsKey(path)
                ? await RepositoryGitChanges.ReadPathPolicyBlobAsync(repository, range.BaseCommit, path, cancellationToken) : "";
            var after = headFiles.ContainsKey(path)
                ? await RepositoryGitChanges.ReadPathPolicyBlobAsync(repository, range.HeadCommit, path, cancellationToken) : "";
            if (PathPolicyCompilation.HasLeadingFileBasedDirective(after.Split('\n'))) owners.Add(path);
            if (!BindingDeclarations(before).SequenceEqual(BindingDeclarations(after), StringComparer.Ordinal))
                sources.UnionWith(headFiles.Keys.Where(IsSource));
        }
        return (sources, owners);
    }

    private static bool IsRepositoryWideCompilerInput(string path, string extension, bool directoryBuildInput) =>
        extension is ".proj" or ".projitems" or ".razor" or ".cshtml" or ".globalconfig"
        || extension is ".props" or ".targets" && !directoryBuildInput
        || IsSource(path) && path.Contains(".Generators/", StringComparison.Ordinal);

    private static IEnumerable<string> BindingDeclarations(string text)
    {
        var root = CSharpSyntaxTree.ParseText(text).GetRoot();
        return ReadBindingDeclarations(root).Concat(root.DescendantTrivia()
            .Where(trivia => trivia.IsKind(SyntaxKind.DisabledTextTrivia))
            .SelectMany(trivia => ReadBindingDeclarations(CSharpSyntaxTree.ParseText(trivia.ToFullString()).GetRoot())));
    }

    private static IEnumerable<string> ReadBindingDeclarations(SyntaxNode root)
    {
        foreach (var directive in root.DescendantNodes().OfType<UsingDirectiveSyntax>()
                     .Where(item => item.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword)))
            yield return Tokens(directive);

        // A project type can shadow the framework even when its consumers never change.
        foreach (var declaration in root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>()
                     .Where(item => item.Identifier.ValueText is "Path" or "File" or "Directory"))
        {
            var enclosingNames = declaration.Ancestors().Select(ancestor => ancestor switch
            {
                BaseNamespaceDeclarationSyntax ns => Tokens(ns.Name),
                BaseTypeDeclarationSyntax type => type.Identifier.ValueText,
                _ => "",
            });
            yield return string.Join("|", enclosingNames.Append(Tokens(declaration)));
        }
    }

    private static async Task<List<Occurrence>> ScanAsync(string root, IReadOnlyCollection<string> paths,
        IReadOnlyCollection<string> requiredPaths, IReadOnlyCollection<string> expandOwners, string dotnet, string scratch,
        CancellationToken cancellationToken)
    {
        // A new compiler owner can make an existing source relevant for the first time. Broad edits also
        // discover files that remain unowned. The explicitly changed sources and exceptions still need owners.
        var contexts = await PathPolicyCompilation.LoadAsync(root, paths, dotnet, scratch, cancellationToken, expandOwners,
            requireAllSources: false);
        var missing = requiredPaths.Except(contexts.Select(context => context.Path), StringComparer.Ordinal).Order(StringComparer.Ordinal).FirstOrDefault();
        if (missing is not null)
            throw new InvalidOperationException($"Path policy could not obtain a C# context for '{missing}'. Verify its project, file-based entry point or fixture ownership.");
        var result = new List<Occurrence>();
        foreach (var context in contexts)
        {
            // MSBuild decides whether this owner can use test helpers. The source role
            // further limits when its diagnostics can recommend a relative fixture path.
            var rootedHelper = context.IsTest ? PathHelper.TestPathUnder : PathHelper.ProductionPathUnder;
            var relativeHelper = context.IsTest && IsFixtureSource(context.Model)
                ? PathHelper.TestRelativePath : rootedHelper;
            foreach (var finding in PathPolicyRules.Scan(context.Model, cancellationToken))
            {
                var location = finding.Source.GetLocation().GetLineSpan().StartLinePosition;
                var source = PathPolicySyntaxIdentity.Create(finding.Source);
                (string Tokens, string Statement)? sink = finding.Sink is { } sinkNode
                    ? PathPolicySyntaxIdentity.Site(sinkNode) : null;
                var sinkBinding = sink.HasValue ? finding.Binding : null;
                var key = PathPolicyExceptions.Key(finding.Rule, context.Path, source, sink, sinkBinding);
                var legacyKey = finding.Rule is "Path.Combine" or "Path.Join"
                    ? PathPolicyExceptions.Key(PathPolicyExceptions.CompatibilityCategory, context.Path, source) : null;
                var anchor = new OccurrenceAnchor(finding.Rule, source, sink, sinkBinding);
                var pairingKey = string.Join("|", finding.Rule, finding.Binding, Member(context.Model, finding.Source, cancellationToken),
                    Tokens(finding.Source), finding.Sink is null ? "" : Tokens(finding.Sink));
                var site = (Site(finding.Source), finding.Sink is null ? "" : Site(finding.Sink));
                var helper = finding.SupportsRelativeReplacement ? relativeHelper : rootedHelper;
                result.Add(new(context.Path, context.Owner, helper, finding.Rule, key, legacyKey, anchor,
                    PairingKey: pairingKey, ApiBinding: finding.Binding, site,
                    finding.Source.SpanStart, location.Line + 1, location.Character + 1,
                    finding.Sink?.SpanStart, finding.Sink?.GetLocation().GetLineSpan().StartLinePosition.Line + 1,
                    finding.Segments));
            }
        }
        return result;
    }

    private static string Member(SemanticModel model, SyntaxNode source, CancellationToken cancellationToken)
    {
        var symbol = model.GetEnclosingSymbol(source.SpanStart, cancellationToken);
        for (var enclosing = symbol; enclosing is not null; enclosing = enclosing.ContainingSymbol)
        {
            if (enclosing.GetDocumentationCommentId() is { } id)
                return id + "|" + (SymbolEqualityComparer.Default.Equals(enclosing, symbol) ? "" : symbol?.Name);
        }
        return "";
    }

    private static string Tokens(SyntaxNode node)
    {
        var builder = new StringBuilder();
        foreach (var token in node.DescendantTokens())
            builder.Append(token.RawKind.ToString(CultureInfo.InvariantCulture)).Append(':')
                .Append(token.Text.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(token.Text);
        return builder.ToString();
    }

    private static string Site(SyntaxNode expression)
    {
        var result = new StringBuilder();
        for (var child = expression; child.Parent is { } node; child = node)
        {
            if (node is BaseMethodDeclarationSyntax or AccessorDeclarationSyntax or LocalFunctionStatementSyntax
                or AnonymousFunctionExpressionSyntax or GlobalStatementSyntax)
                break;
            if (node is not (StatementSyntax or ElseClauseSyntax or SwitchSectionSyntax or SwitchExpressionArmSyntax
                or ConditionalExpressionSyntax or CatchClauseSyntax or FinallyClauseSyntax or ArrowExpressionClauseSyntax))
                continue;

            result.Append(node.RawKind).Append(':');
            if (node is SwitchSectionSyntax section)
                foreach (var label in section.Labels)
                    result.Append(Tokens(label));
            if (node is ConditionalExpressionSyntax ternary)
                result.Append(ternary.WhenTrue == child ? "true:" : ternary.WhenFalse == child ? "false:" : "condition:");

            SyntaxNode? context = node switch
            {
                IfStatementSyntax conditional => conditional.Condition,
                WhileStatementSyntax loop => loop.Condition,
                DoStatementSyntax loop => loop.Condition,
                ForStatementSyntax loop => loop.Condition,
                ForEachStatementSyntax loop => loop.Expression,
                SwitchStatementSyntax selection => selection.Expression,
                ConditionalExpressionSyntax conditionalExpression => conditionalExpression.Condition,
                CatchClauseSyntax handler => (SyntaxNode?)handler.Filter ?? handler.Declaration,
                SwitchExpressionArmSyntax arm => arm.Pattern,
                _ => null,
            };
            if (context is not null)
                result.Append(Tokens(context));
        }
        return result.ToString();
    }

    private static HashSet<BoundPosition> ValidateExceptions(PathPolicyExceptions exceptions, IEnumerable<Occurrence> occurrences)
    {
        var byKey = occurrences.SelectMany(item => item.ExceptionIdentities())
            .ToLookup(item => (item.Category, item.Key));
        var approved = new HashSet<BoundPosition>();
        foreach (var entry in exceptions.Entries)
        {
            var matches = byKey[(entry.Category, entry.Key)].Select(item => item.BoundPosition)
                .Where(item => item.Position.Path == entry.Path).Distinct().ToArray();
            if (matches.Select(item => item.Position).Distinct().Take(2).Count() != 1)
                throw new InvalidOperationException($"Path policy exception '{entry.Key}' is {(matches.Length == 0 ? "stale" : "ambiguous")}. Update or remove it in {PathPolicyExceptions.RepositoryPath}.");
            if (approved.Overlaps(matches))
                throw new InvalidOperationException($"Path policy exception '{entry.Key}' duplicates another exception for the same occurrence.");
            approved.UnionWith(matches);
        }
        return approved;
    }

    private static async Task<HashSet<Occurrence>> PairAsync(string repository, RepositoryChangeSet range, string oldPath,
        string newPath, Occurrence[] before, Occurrence[] after, IReadOnlyDictionary<string, string> renamed,
        bool unchangedText, CancellationToken cancellationToken)
    {
        var result = new HashSet<Occurrence>();
        var baseGroups = before.ToLookup(item => (item.Owner, item.PairingKey));
        IReadOnlyList<Hunk>? hunks = unchangedText ? [] : null;
        foreach (var current in after.GroupBy(item => (Owner: BaseOwner(item.Owner, renamed), item.PairingKey)))
        {
            var old = baseGroups[current.Key].ToList();
            if (old.Count == 0) continue;
            var pending = current.ToList();
            var repeated = old.Count > 1 || pending.Count > 1;
            hunks ??= await ReadHunksAsync(repository, range, oldPath, newPath, cancellationToken);
            foreach (var item in pending.ToArray())
            {
                var mapped = MapLine(item.Line, hunks);
                if (mapped is null) continue;
                var sinkMapped = item.SinkLine is { } sink ? MapLine(sink, hunks) : null;
                var sameLine = old.Where(candidate => candidate.Site == item.Site && candidate.Line == mapped && candidate.Column == item.Column &&
                    candidate.SinkLine == sinkMapped).Take(2).ToArray();
                if (sameLine.Length != 1) continue;
                old.Remove(sameLine[0]);
                pending.Remove(item);
                result.Add(item);
            }

            foreach (var currentAnchor in pending.GroupBy(item => (item.Anchor, item.Site))
                .Where(group => group.Count() == 1).ToArray())
            {
                var anchored = old.Where(item => (item.Anchor, item.Site) == currentAnchor.Key).Take(2).ToArray();
                if (anchored.Length != 1) continue;
                var item = currentAnchor.Single();
                if (!repeated && (!Corresponds(anchored[0].Line, item.Line, hunks)
                    || !Corresponds(anchored[0].SinkLine, item.SinkLine, hunks)))
                    continue;
                old.Remove(anchored[0]);
                pending.Remove(item);
                result.Add(item);
            }
            if (!repeated && old.Count == 1 && pending.Count == 1 && old[0].Site == pending[0].Site
                && Corresponds(old[0].Line, pending[0].Line, hunks)
                && Corresponds(old[0].SinkLine, pending[0].SinkLine, hunks))
                result.Add(pending[0]);
            if (repeated && old.Count > 0 && pending.Count > 0)
                throw new InvalidOperationException($"C# path policy could not match repeated occurrences in '{newPath}' near line {pending[0].Line}. Separate the edits or make the expression's owning statement distinct.");
        }
        return result;
    }

    private static PathPolicyOwner BaseOwner(PathPolicyOwner owner, IReadOnlyDictionary<string, string> renamed)
        => renamed.TryGetValue(owner.EntryPath, out var previous) ? owner with { EntryPath = previous } : owner;

    private static bool Corresponds(int? before, int? after, IReadOnlyList<Hunk> hunks)
    {
        if (after is null)
            return before is null;
        if (MapLine(after.Value, hunks) == before && before is not null)
            return true;
        return hunks.Any(hunk =>
            before >= hunk.OldStart && before < hunk.OldStart + hunk.OldCount
            && after >= hunk.NewStart && after < hunk.NewStart + hunk.NewCount);
    }

    private static async Task<IReadOnlyList<Hunk>> ReadHunksAsync(string repository, RepositoryChangeSet range, string oldPath,
        string newPath, CancellationToken cancellationToken)
    {
        var diff = await RepositoryGitChanges.ReadIdentityAsync(repository, cancellationToken, "--no-replace-objects", "diff", "--no-ext-diff",
            "--no-textconv", "--no-color", "--diff-algorithm=myers", "--unified=0",
            range.BaseCommit + ":" + oldPath, range.HeadCommit + ":" + newPath);
        return diff.Split('\n').Select(line => HunkHeader().Match(line)).Where(match => match.Success)
            .Select(match => new Hunk(Number(match, 1, 0), Number(match, 2, 1), Number(match, 3, 0), Number(match, 4, 1))).ToArray();
    }

    private static int Number(Match match, int group, int fallback) =>
        match.Groups[group].Success ? int.Parse(match.Groups[group].Value, CultureInfo.InvariantCulture) : fallback;

    private static int? MapLine(int line, IReadOnlyList<Hunk> hunks)
    {
        var offset = 0;
        foreach (var hunk in hunks)
        {
            var newUnchanged = hunk.NewStart + (hunk.NewCount == 0 ? 1 : 0);
            if (line < newUnchanged) break;
            if (line < newUnchanged + hunk.NewCount) return null;
            var oldUnchanged = hunk.OldStart + (hunk.OldCount == 0 ? 1 : 0);
            offset = oldUnchanged + hunk.OldCount - newUnchanged - hunk.NewCount;
        }
        return line + offset;
    }

    private static bool IsFixtureSource(SemanticModel model)
    {
        var path = model.SyntaxTree.FilePath.Replace('\\', '/');
        if (path.Contains("/tests/", StringComparison.OrdinalIgnoreCase)
            || path.Contains(".Tests/", StringComparison.OrdinalIgnoreCase))
            return true;

        var assemblyName = model.Compilation.AssemblyName ?? string.Empty;
        return assemblyName.Contains(".Tests", StringComparison.OrdinalIgnoreCase)
            || model.Compilation.ReferencedAssemblyNames.Any(reference =>
                reference.Name.Contains("xunit", StringComparison.OrdinalIgnoreCase)
                || reference.Name.Contains("nunit", StringComparison.OrdinalIgnoreCase)
                || reference.Name.Contains("mstest", StringComparison.OrdinalIgnoreCase));
    }

    private static string OwnerLabels(IEnumerable<Occurrence> occurrences) =>
        SafeText(string.Join(", ", occurrences.Select(item => item.Owner.ToString())
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)));

    private static string Recommendation(Occurrence occurrence)
    {
        const string testReference = " Reference tests/ForgeTrust.AppSurface.Testing if needed.";
        var (helper, preservedSegments, reference) = occurrence.Helper switch
        {
            PathHelper.TestRelativePath => ("TestPathUtils.RelativePath", "every relative segment", testReference),
            PathHelper.TestPathUnder => ("TestPathUtils.PathUnder", "the root and every child segment", testReference),
            _ => ("PathUtils.PathUnder", "the root and every child segment", " The helper is in ForgeTrust.AppSurface.Core."),
        };
        var segments = occurrence.Segments is { Count: > 0 } values ? $" ({string.Join(", ", values)})" : "";
        return $"Use {helper}, preserving {preservedSegments}{segments}.{reference}";
    }

    [GeneratedRegex(@"^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@", RegexOptions.CultureInvariant)]
    private static partial Regex HunkHeader();

    private readonly record struct Hunk(int OldStart, int OldCount, int NewStart, int NewCount);
    private readonly record struct Position(string Path, int Start, int? SinkStart, string Rule);
    private readonly record struct BoundPosition(Position Position, string ApiBinding);
    private readonly record struct OccurrenceAnchor(string Rule, PathPolicySyntaxIdentity Source,
        (string Tokens, string Statement)? Sink, string? SinkBinding);
    private enum PathHelper { ProductionPathUnder, TestPathUnder, TestRelativePath }
    private sealed record Occurrence(string Path, PathPolicyOwner Owner, PathHelper Helper, string Rule, string ExceptionKey,
        string? CompatibilityKey, OccurrenceAnchor Anchor,
        string PairingKey, string ApiBinding, (string Source, string Sink) Site, int Start, int Line, int Column, int? SinkStart, int? SinkLine,
        IReadOnlyList<string>? Segments)
    {
        internal Position Position => new(Path, Start, SinkStart, Rule);
        internal BoundPosition BoundPosition => new(Position, ApiBinding);

        internal IEnumerable<(string Category, string Key, BoundPosition BoundPosition)> ExceptionIdentities()
        {
            yield return (Rule, ExceptionKey, BoundPosition);
            if (CompatibilityKey is not null)
                yield return (PathPolicyExceptions.CompatibilityCategory, CompatibilityKey, BoundPosition);
        }
    }
}
