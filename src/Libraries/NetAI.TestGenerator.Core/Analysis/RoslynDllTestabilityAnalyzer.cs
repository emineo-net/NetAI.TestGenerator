using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using NetAI.TestGenerator.Core.Models;
using NetAI.TestGenerator.Core.Models.Enums;
#if !NETSTANDARD2_0
using Microsoft.Build.Locator;
using Microsoft.CodeAnalysis.MSBuild;
#endif

namespace NetAI.TestGenerator.Core.Analysis;

/// <summary>Roslyn testability analyzer, tuned for small local LLMs (Qwen 2.5 14B etc.).</summary>
public sealed class RoslynDllTestabilityAnalyzer
{
    private static readonly SymbolDisplayFormat FqFormat =
        SymbolDisplayFormat.FullyQualifiedFormat.WithGlobalNamespaceStyle(SymbolDisplayGlobalNamespaceStyle.Omitted);

    private static readonly IReadOnlyDictionary<string, (string Abstraction, string? Package)> StaticApiAbstractions =
        new Dictionary<string, (string, string?)>(StringComparer.Ordinal)
        {
            ["System.IO.File"] = ("IFileSystem", "System.IO.Abstractions"),
            ["System.IO.Directory"] = ("IFileSystem", "System.IO.Abstractions"),
            ["System.IO.Path"] = ("IPath", "System.IO.Abstractions"),
            ["System.IO.FileStream"] = ("IFileSystem", "System.IO.Abstractions"),
            ["System.DateTime"] = ("TimeProvider", null),
            ["System.DateTimeOffset"] = ("TimeProvider", null),
            ["System.Guid"] = ("IGuidProvider", null),
            ["System.Random"] = ("IRandom", null),
            ["System.Environment"] = ("IEnvironment", null),
            ["System.Console"] = ("IConsole", null),
            ["System.Net.Http.HttpClient"] = ("IHttpClientFactory", "Microsoft.Extensions.Http"),
            ["System.Threading.Thread"] = ("Task / TimeProvider", null),
            ["System.Diagnostics.Process"] = ("IProcessRunner", null),
            ["System.IO.Compression.ZipFile"] = ("IZipService", null),
            ["System.AppDomain"] = ("IAppEnvironment", null)
        };

    /// <summary>
    /// For types whose static API is mostly deterministic, only these members are a test blocker (clock, randomness,
    /// machine state). <c>Path.Combine</c>, <c>Guid.Empty</c>, <c>DateTime.Parse</c> or <c>Environment.NewLine</c> are not.
    /// Types not listed here (File, Directory, Console, ...) block on every static member.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, HashSet<string>> NonDeterministicStaticMembers =
        new Dictionary<string, HashSet<string>>(StringComparer.Ordinal)
        {
            ["System.IO.Path"] = new(StringComparer.Ordinal) { "GetTempPath", "GetTempFileName", "GetRandomFileName", "GetFullPath" },
            ["System.DateTime"] = new(StringComparer.Ordinal) { "Now", "UtcNow", "Today" },
            ["System.DateTimeOffset"] = new(StringComparer.Ordinal) { "Now", "UtcNow" },
            ["System.Guid"] = new(StringComparer.Ordinal) { "NewGuid", "CreateVersion7" },
            ["System.Environment"] = new(StringComparer.Ordinal)
            {
                "GetEnvironmentVariable", "GetEnvironmentVariables", "SetEnvironmentVariable", "GetFolderPath", "CurrentDirectory",
                "MachineName", "UserName", "UserDomainName", "TickCount", "TickCount64", "ProcessId", "ProcessPath", "Exit",
                "GetCommandLineArgs", "CommandLine", "ExpandEnvironmentVariables", "GetLogicalDrives", "SystemDirectory",
                "WorkingSet", "StackTrace", "FailFast"
            }
        };

    /// <summary>True if a static member access ties the method to real time, randomness or machine state.</summary>
    private static bool IsBlockingStaticUse(ISymbol member)
    {
        if (!member.IsStatic)
        {
            return false;
        }

        var typeName = member.ContainingType?.OriginalDefinition.ToDisplayString(FqFormat);
        return typeName is null || !NonDeterministicStaticMembers.TryGetValue(typeName, out var blocking) || blocking.Contains(member.Name);
    }

    private static readonly HashSet<string> WpfBaseTypes = new(StringComparer.Ordinal)
    {
        "System.Windows.Window",
        "System.Windows.Controls.UserControl",
        "System.Windows.Controls.Page",
        "System.Windows.Controls.Control",
        "System.Windows.Controls.ContentControl",
        "System.Windows.Controls.ItemsControl",
        "System.Windows.FrameworkElement",
        "System.Windows.UIElement",
        "System.Windows.Media.Visual",
        "System.Windows.Media.Media3D.Visual3D",
        "System.Windows.DependencyObject",
        "System.Windows.Threading.DispatcherObject",
        "System.Windows.Application"
    };

    private static readonly TestFrameworkProfile DefaultProfile =
        TestFrameworkProfile.Create(TestFramework.xUnit, MockFramework.Moq, true, false);

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Compilation, IReadOnlyList<string>>
        CompilationErrorCache = new();

    private readonly AnalyzerOptions _options;

    /// <summary>Initializes a roslyn dll testability analyzer instance.</summary>
    public RoslynDllTestabilityAnalyzer(AnalyzerOptions? options = null)
    {
        _options = options ?? new AnalyzerOptions();
    }

    /// <summary>Analyzes the specified source.</summary>
    public Task<TestabilityReport> AnalyzeFromSourceFilesAsync(IEnumerable<string> sourceFilePaths, IEnumerable<string> referenceDllPaths,
        string methodName, string? documentName = null, CancellationToken ct = default)
    {
        var compilation = BuildCompilation(sourceFilePaths, referenceDllPaths);
        return AnalyzeFromCompilationAsync(compilation, methodName, documentName, ct);
    }

    /// <summary>Analyzes the specified source.</summary>
    public Task<TestabilityReport> AnalyzeFromDirectoryAsync(string directory, IEnumerable<string> referenceDllPaths, string methodName,
        string? documentName = null, string searchPattern = "*.cs", bool recursive = true, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new ArgumentException("Directory must not be empty.", nameof(directory));
        }

        if (!Directory.Exists(directory))
        {
            throw new DirectoryNotFoundException(directory);
        }

        var option = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
        var files = Directory.GetFiles(directory, searchPattern, option)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")).ToList();

        return AnalyzeFromSourceFilesAsync(files, referenceDllPaths, methodName, documentName, ct);
    }

    /// <summary>Analyzes the specified source.</summary>
    public Task<TestabilityReport> AnalyzeFromCompilationAsync(Compilation compilation, string methodName, string? documentName = null,
        CancellationToken ct = default)
    {
        if (compilation is null)
        {
            throw new ArgumentNullException(nameof(compilation));
        }

        var result = FindMethodAcrossTrees(compilation, methodName, documentName, ct);
        if (result is null)
        {
            if (!string.IsNullOrWhiteSpace(documentName) &&
                !compilation.SyntaxTrees.Any(t => MatchesDocumentPath(t.FilePath, documentName!)))
            {
                var available = compilation.SyntaxTrees.Select(t => Path.GetFileName(t.FilePath)).Where(n => !string.IsNullOrEmpty(n))
                    .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.OrdinalIgnoreCase);

                throw new InvalidOperationException($"Document '{documentName}' was not found in the compilation. " +
                                                    $"Available documents: {string.Join(", ", available)}");
            }

            throw new InvalidOperationException($"Method '{methodName}' was not found in any source file.");
        }

        var (tree, methodDecl) = result.Value;
        var model = compilation.GetSemanticModel(tree);
        var methodSymbol = model.GetDeclaredSymbol(methodDecl, ct) ?? throw new InvalidOperationException("No method symbol was found.");

        var documentNameResolved = ResolveDocumentName(documentName, tree);
        var report = BuildReport(documentNameResolved, methodSymbol, methodDecl, model, compilation);
        return Task.FromResult(report);
    }

    /// <summary>Analyzes the specified source.</summary>
    public Task<TestabilityReport> AnalyzeFromCompilationAsync(Compilation compilation, MethodDeclarationSyntax methodDeclaration,
        CancellationToken ct = default)
    {
        if (compilation is null)
        {
            throw new ArgumentNullException(nameof(compilation));
        }

        if (methodDeclaration is null)
        {
            throw new ArgumentNullException(nameof(methodDeclaration));
        }

        var (tree, localDecl) = FindEquivalentDeclaration(compilation, methodDeclaration, ct) ??
                                throw new InvalidOperationException(
                                    $"Method '{methodDeclaration.Identifier.Text}' was not found in the compilation.");

        var model = compilation.GetSemanticModel(tree);
        var methodSymbol = model.GetDeclaredSymbol(localDecl, ct) ?? throw new InvalidOperationException("No method symbol was found.");

        var report = BuildReport(ResolveDocumentName(null, tree), methodSymbol, localDecl, model, compilation);
        return Task.FromResult(report);
    }

#if !NETSTANDARD2_0
    /// <summary>Analyzes a method in the specified solution.</summary>
    public async Task<TestabilityReport> AnalyzeFromSolutionAsync(
        string solutionPath, string documentName, string methodName, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(solutionPath)) throw new ArgumentException("Solution path must not be empty.", nameof(solutionPath));
        if (!File.Exists(solutionPath)) throw new FileNotFoundException("Solution file not found.", solutionPath);

        EnsureMSBuildRegistered();
        using var workspace = CreateMsBuildWorkspace();
        workspace.SkipUnrecognizedProjects = true;
        workspace.WorkspaceFailed += (_, e) =>
            System.Diagnostics.Debug.WriteLine($"[MSBuildWorkspace] {e.Diagnostic.Kind}: {e.Diagnostic.Message}");

        var solution = await workspace.OpenSolutionAsync(solutionPath, cancellationToken: ct).ConfigureAwait(false);
        var document = solution.Projects.SelectMany(project => project.Documents)
            .FirstOrDefault(candidate => MatchesDocument(candidate, documentName))
            ?? throw new InvalidOperationException(
                $"Document '{documentName}' was not found in solution '{Path.GetFileName(solutionPath)}'.");

        return await AnalyzeDocumentAsync(document, methodName, ct).ConfigureAwait(false);
    }

    /// <summary>Analyzes a method in the specified project.</summary>
    public async Task<TestabilityReport> AnalyzeFromProjectAsync(
        string projectPath, string documentName, string methodName, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(projectPath)) throw new ArgumentException("Project path must not be empty.", nameof(projectPath));
        if (!File.Exists(projectPath)) throw new FileNotFoundException("Project file not found.", projectPath);

        EnsureMSBuildRegistered();
        using var workspace = CreateMsBuildWorkspace();
        workspace.SkipUnrecognizedProjects = true;
        workspace.WorkspaceFailed += (_, e) =>
            System.Diagnostics.Debug.WriteLine($"[MSBuildWorkspace] {e.Diagnostic.Kind}: {e.Diagnostic.Message}");

        var project = await workspace.OpenProjectAsync(projectPath, cancellationToken: ct).ConfigureAwait(false);
        var document = project.Documents.FirstOrDefault(candidate => MatchesDocument(candidate, documentName))
            ?? throw new InvalidOperationException(
                $"Document '{documentName}' was not found in project '{Path.GetFileName(projectPath)}'.");

        return await AnalyzeDocumentAsync(document, methodName, ct).ConfigureAwait(false);
    }

    /// <summary>Analyzes a method in the specified document.</summary>
    public async Task<TestabilityReport> AnalyzeDocumentAsync(
        Document document, string methodName, CancellationToken ct = default)
    {
        if (document is null) throw new ArgumentNullException(nameof(document));
        if (string.IsNullOrWhiteSpace(methodName)) throw new ArgumentException("Method name must not be empty.", nameof(methodName));

        var compilation = await document.Project.GetCompilationAsync(ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Compilation could not be created for the document's project.");
        var tree = await document.GetSyntaxTreeAsync(ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Syntax tree is missing for the document.");
        var model = compilation.GetSemanticModel(tree);
        var methodDecl = tree.GetRoot(ct).DescendantNodes().OfType<MethodDeclarationSyntax>()
            .FirstOrDefault(method => method.Identifier.Text == methodName)
            ?? throw new InvalidOperationException($"Method '{methodName}' was not found in document '{document.Name}'.");
        var methodSymbol = model.GetDeclaredSymbol(methodDecl, ct) as IMethodSymbol
            ?? throw new InvalidOperationException("No method symbol was found.");

        return BuildReport(document.Name, methodSymbol, methodDecl, model, compilation);
    }

    /// <summary>Loads a compilation for a document through MSBuild.</summary>
    public async Task<(IDisposable Workspace, Compilation? Compilation)> LoadCompilationFromMsbuildAsync(
        string? solutionPath, string? projectPath, string documentName,
        Action<string>? logInfo = null, CancellationToken ct = default)
    {
        EnsureMSBuildRegistered();
        var workspace = CreateMsBuildWorkspace();
        workspace.SkipUnrecognizedProjects = true;
        workspace.WorkspaceFailed += (_, e) =>
            logInfo?.Invoke($"[MSBuildWorkspace] {e.Diagnostic.Kind}: {e.Diagnostic.Message}");

        try
        {
            Document? document = null;
            if (!string.IsNullOrWhiteSpace(solutionPath))
            {
                var solution = await workspace.OpenSolutionAsync(solutionPath!, cancellationToken: ct).ConfigureAwait(false);
                document = solution.Projects.SelectMany(project => project.Documents)
                    .FirstOrDefault(candidate => MatchesDocument(candidate, documentName));
            }
            else if (!string.IsNullOrWhiteSpace(projectPath))
            {
                var project = await workspace.OpenProjectAsync(projectPath!, cancellationToken: ct).ConfigureAwait(false);
                document = project.Documents.FirstOrDefault(candidate => MatchesDocument(candidate, documentName));
            }

            if (document is null)
            {
                workspace.Dispose();
                return (new NoopDisposable(), null);
            }

            var compilation = await document.Project.GetCompilationAsync(ct).ConfigureAwait(false);
            return (workspace, compilation);
        }
        catch
        {
            // Do not leak the workspace (and its MSBuild resources) when loading fails or is cancelled.
            workspace.Dispose();
            throw;
        }
    }

    private static void EnsureMSBuildRegistered()
    {
        if (!MSBuildLocator.IsRegistered) MSBuildLocator.RegisterDefaults();
    }

    private static bool MatchesDocument(Document document, string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        if (string.Equals(document.Name, name, StringComparison.OrdinalIgnoreCase)) return true;
        return MatchesDocumentPath(document.FilePath, name);
    }

    private sealed class NoopDisposable : IDisposable
    {
        public void Dispose() { }
    }
#endif
    private static (SyntaxTree Tree, MethodDeclarationSyntax Method)? FindEquivalentDeclaration(Compilation compilation,
        MethodDeclarationSyntax external, CancellationToken ct)
    {
        // The declaration already belongs to the compilation: use it as is (name + parameter count is ambiguous for overloads).
        if (external.SyntaxTree is { } ownTree && compilation.ContainsSyntaxTree(ownTree))
        {
            return (ownTree, external);
        }

        var methodName = external.Identifier.Text;
        var signature = GetSignatureKey(external);
        var externalPath = external.SyntaxTree?.FilePath;
        var externalFileName = string.IsNullOrEmpty(externalPath) ? null : Path.GetFileName(externalPath);

        // Search order: same full path, then same file name (two files may share a name), then every tree.
        var passes = new List<Func<SyntaxTree, bool>>();
        if (!string.IsNullOrEmpty(externalPath))
        {
            passes.Add(t => string.Equals(t.FilePath, externalPath, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrEmpty(externalFileName))
        {
            passes.Add(t => !string.IsNullOrEmpty(t.FilePath) &&
                            string.Equals(Path.GetFileName(t.FilePath), externalFileName, StringComparison.OrdinalIgnoreCase));
        }

        passes.Add(_ => true);

        foreach (var pass in passes)
        {
            foreach (var tree in compilation.SyntaxTrees.Where(pass))
            {
                ct.ThrowIfCancellationRequested();
                var match = FindMethodInTree(tree, methodName, signature, ct);
                if (match != null)
                {
                    return (tree, match);
                }
            }
        }

        return null;
    }

    private static MethodDeclarationSyntax? FindMethodInTree(SyntaxTree tree, string methodName, string signature, CancellationToken ct)
    {
        var root = tree.GetRoot(ct);
        return root.DescendantNodes().OfType<MethodDeclarationSyntax>()
            .FirstOrDefault(m => m.Identifier.Text == methodName && GetSignatureKey(m) == signature);
    }

    /// <summary>Containing type, type parameter count and parameter types: distinguishes overloads with the same parameter count.</summary>
    private static string GetSignatureKey(MethodDeclarationSyntax method)
    {
        var containingType = (method.Parent as BaseTypeDeclarationSyntax)?.Identifier.Text ?? string.Empty;
        var parameters = method.ParameterList.Parameters.Select(p =>
            string.Concat(p.Modifiers.Select(m => m.Text + " ")) + (p.Type?.WithoutTrivia().ToString() ?? string.Empty));
        return $"{containingType}`{method.TypeParameterList?.Parameters.Count ?? 0}({string.Join(",", parameters)})";
    }

    /// <summary>Builds a Roslyn compilation from source files and assembly references.</summary>
    public static CSharpCompilation BuildCompilation(IEnumerable<string> sourceFilePaths, IEnumerable<string> referenceDllPaths,
        string assemblyName = "TestabilityAnalysis", CSharpParseOptions? parseOptions = null,
        CSharpCompilationOptions? compilationOptions = null)
    {
        if (sourceFilePaths is null)
        {
            throw new ArgumentNullException(nameof(sourceFilePaths));
        }

        parseOptions ??= new CSharpParseOptions(LanguageVersion.Latest);

        var trees = new List<SyntaxTree>();
        foreach (var path in sourceFilePaths)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                continue;
            }

            try
            {
                var text = File.ReadAllText(path);
                trees.Add(CSharpSyntaxTree.ParseText(text, parseOptions, path));
            }
            catch
            {
            }
        }

        var references = new List<MetadataReference>();
        if (referenceDllPaths != null)
        {
            foreach (var dll in referenceDllPaths)
            {
                if (string.IsNullOrWhiteSpace(dll) || !File.Exists(dll))
                {
                    continue;
                }

                try
                {
                    references.Add(MetadataReference.CreateFromFile(dll));
                }
                catch
                {
                }
            }
        }

        return CSharpCompilation.Create(assemblyName, trees, references,
            compilationOptions ?? new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Debug));
    }

    private TestabilityReport BuildReport(string documentName, IMethodSymbol method, MethodDeclarationSyntax syntax, SemanticModel model,
        Compilation compilation)
    {
        var errors = GetCompilationErrors(compilation).Take(_options.MaxDiagnostics).ToList();

        var methodFact = BuildMethodFact(method);
        var (typeFacts, instanceFieldTypes) = CollectReferencedTypes(method, compilation);
        var verdict = EvaluateTestability(methodFact, typeFacts, instanceFieldTypes, GetEffectiveAccessibility(method));
        var recs = BuildRecommendations(methodFact, typeFacts, instanceFieldTypes);

        var callGraph = new List<string> { methodFact.Signature };

        var requiresSta = DetectStaRequirement(method.ContainingType);

        var strategy = DetermineStrategy(methodFact, verdict.IsDirectlyTestable, verdict.Blockers);

        var skipReason = strategy == UnitTestSkeletonGenerator.TestStrategy.RefactorFirst ? BuildRefactorFirstReason(methodFact) : null;

        var profile = _options.TestFrameworkProfile ?? DefaultProfile;

        UnitTestSkeletonGenerator.GeneratorResult? skeleton = null;
        try
        {
            skeleton = UnitTestSkeletonGenerator.GenerateFromMethod(method, profile, requiresSta, strategy, recs.SourceRefactoring,
                skipReason);
        }
        catch (Exception ex)
        {
            errors.Add($"// Skeleton generation failed: {ex.Message}");
        }

        return new TestabilityReport
        {
            GeneratedAt = DateTimeOffset.UtcNow,
            DocumentName = documentName,
            Method = methodFact,
            ReferencedTypes = typeFacts,
            Verdict = verdict.Text,
            IsDirectlyTestable = verdict.IsDirectlyTestable,
            Blockers = verdict.Blockers,
            Recommendations = recs.SourceRefactoring.Concat(recs.TestStrategy).Distinct().ToList(),
            SourceRefactoringRecommendations = recs.SourceRefactoring,
            TestStrategyRecommendations = recs.TestStrategy,
            CompilationErrors = errors,
            AnalyzedCallGraph = callGraph,
            TestSkeleton = skeleton,
            RequiresSta = requiresSta,
            Strategy = strategy
        };
    }

    private static IReadOnlyList<string> GetCompilationErrors(Compilation compilation)
    {
        // GetDiagnostics() binds the whole compilation; compute it once per compilation instance, not once per method.
        return CompilationErrorCache.GetValue(compilation, c => c.GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .Select(d => d.ToString())
            .ToList());
    }

    private static UnitTestSkeletonGenerator.TestStrategy DetermineStrategy(MethodFact method, bool isDirectlyTestable,
        List<string> blockers)
    {
        if (method.IsAsyncVoid)
        {
            return UnitTestSkeletonGenerator.TestStrategy.RefactorFirst;
        }

        if (isDirectlyTestable)
        {
            return UnitTestSkeletonGenerator.TestStrategy.Direct;
        }

        var onlyPrivateAccessBlocker = method.Accessibility == "Private" && blockers.Count == 1 &&
                                       blockers[0].StartsWith("Method is 'Private'", StringComparison.Ordinal);

        if (onlyPrivateAccessBlocker)
        {
            return UnitTestSkeletonGenerator.TestStrategy.Reflection;
        }

        return UnitTestSkeletonGenerator.TestStrategy.RefactorFirst;
    }

    private static string BuildRefactorFirstReason(MethodFact method)
    {
        if (method.IsAsyncVoid)
        {
            return "requires refactoring: async void method must become an awaitable async Task";
        }

        return "requires production-code refactoring before a test can be written";
    }

    private static bool DetectStaRequirement(INamedTypeSymbol? type)
    {
        if (type is null)
        {
            return false;
        }

        for (var current = type; current is not null; current = current.BaseType)
        {
            var fullName = current.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat).Replace("global::", string.Empty);

            if (WpfBaseTypes.Contains(fullName))
            {
                return true;
            }
        }

        return false;
    }

    private static MethodFact BuildMethodFact(IMethodSymbol method)
    {
        var parameters = method.Parameters.Select(p => new ParameterFact
        {
            Name = p.Name,
            Type = p.Type.ToDisplayString(FqFormat),
            IsOptional = p.IsOptional,
            HasDefaultValue = p.HasExplicitDefaultValue,
            DefaultValue = p.HasExplicitDefaultValue ? p.ExplicitDefaultValue?.ToString() : null,
            RefKind = p.RefKind.ToString(),
            IsParams = p.IsParams,
            IsNullable = p.Type.NullableAnnotation == NullableAnnotation.Annotated,
            IsCancellationToken = p.Type.ToDisplayString(FqFormat) == "System.Threading.CancellationToken"
        }).ToList();

        var returnTypeName = method.ReturnType.ToDisplayString(FqFormat);

        // Not a name-prefix check: that would also match TaskCompletionSource<T> or TaskFactory.
        var isTaskLike = UnitTestSkeletonGenerator.IsTaskLike(method.ReturnType);

        return new MethodFact
        {
            Name = method.Name,
            Signature = method.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
            ReturnType = returnTypeName,
            Accessibility = method.DeclaredAccessibility.ToString(),
            IsStatic = method.IsStatic,
            IsAsync = method.IsAsync,
            ReturnsVoid = method.ReturnsVoid,
            IsAsyncVoid = method.IsAsync && method.ReturnsVoid,
            IsVirtual = method.IsVirtual,
            IsOverride = method.IsOverride,
            IsAbstract = method.IsAbstract,
            IsIterator = false,
            IsExtension = method.IsExtensionMethod,
            ReturnsTask = isTaskLike,
            HasCancellationToken = parameters.Any(p => p.IsCancellationToken),
            GenericParameters = method.TypeParameters.Select(tp => tp.Name).ToList(),
            Attributes = new List<string>(),
            ThrownExceptions = new List<string>(),
            ContainingType = BuildContainingTypeFact(method.ContainingType),
            Parameters = parameters
        };
    }

    private static TypeFact BuildContainingTypeFact(INamedTypeSymbol containing)
    {
        return new TypeFact
        {
            FullName = containing.ToDisplayString(FqFormat),
            Namespace = containing.ContainingNamespace?.ToDisplayString() ?? "",
            Kind = KindOf(containing),
            Accessibility = containing.DeclaredAccessibility.ToString(),
            IsStatic = containing.IsStatic,
            IsSealed = containing.IsSealed,
            IsAbstract = containing.IsAbstract,
            IsInterface = containing.TypeKind == TypeKind.Interface,
            IsRecord = containing.IsRecord,
            IsValueType = containing.IsValueType,
            IsDelegate = containing.TypeKind == TypeKind.Delegate,
            IsEnum = containing.TypeKind == TypeKind.Enum,
            Mockable = ClassMockability(containing),
            UsedStatically = false,
            DependencyKind = ClassifyDependencyKind(containing),
            BaseType = containing.BaseType?.ToDisplayString(FqFormat) ?? "",
            AllBaseTypes = new List<string>(),
            Interfaces = GetImplementedInterfaces(containing),
            Constructors = GetPublicInstanceConstructors(containing),
            PublicMethods = GetPublicMethodSignatures(containing),
            VirtualMemberCount = containing.GetMembers().Count(m => m.IsVirtual || m.IsAbstract || m.IsOverride),
            MemberCount = containing.GetMembers().Length
        };
    }

    private static List<string> GetPublicMethodSignatures(INamedTypeSymbol type)
    {
        return type.GetMembers()
            .OfType<IMethodSymbol>()
            .Where(m => !m.IsImplicitlyDeclared)
            .Where(m => m.DeclaredAccessibility == Accessibility.Public)
            .Where(m => m.MethodKind == MethodKind.Ordinary)
            .Select(m => m.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat))
            .ToList();
    }

    private static List<string> GetPublicInstanceConstructors(INamedTypeSymbol type)
    {
        return type.InstanceConstructors
            .Where(c => !c.IsStatic && c.DeclaredAccessibility == Accessibility.Public)
            .Select(c => c.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat))
            .ToList();
    }

    private static List<string> GetImplementedInterfaces(INamedTypeSymbol type)
    {
        return type.AllInterfaces.Select(i => i.ToDisplayString(FqFormat)).ToList();
    }

    private (List<TypeFact> Types, HashSet<string> InstanceFieldTypes) CollectReferencedTypes(IMethodSymbol root, Compilation compilation)
    {
        var seen = new Dictionary<string, TypeFact>(StringComparer.Ordinal);
        var instanceFieldTypes = new HashSet<string>(StringComparer.Ordinal);

        void Add(ITypeSymbol? symbol, bool staticUse, UsageKind usage)
        {
            if (symbol is null)
            {
                return;
            }

            if (symbol is ITypeParameterSymbol)
            {
                return;
            }

            // Skip primitives, but keep special types that have a static-API abstraction (e.g. System.DateTime).
            if (symbol.SpecialType != SpecialType.None &&
                !StaticApiAbstractions.ContainsKey(symbol.OriginalDefinition.ToDisplayString(FqFormat)))
            {
                return;
            }

            if (symbol is not INamedTypeSymbol named)
            {
                return;
            }

            if (named.IsGenericType)
            {
                foreach (var arg in named.TypeArguments)
                {
                    Add(arg, staticUse, usage);
                }
            }

            var full = named.OriginalDefinition.ToDisplayString(FqFormat);
            if (string.IsNullOrWhiteSpace(full))
            {
                return;
            }

            if (UnitTestSkeletonGenerator.IsTaskLike(named))
            {
                return;
            }

            if (full.StartsWith("System.Nullable", StringComparison.Ordinal))
            {
                return;
            }

            var isFramework = named.ContainingNamespace?.ToDisplayString().StartsWith("System", StringComparison.Ordinal) == true;

            if (isFramework && !StaticApiAbstractions.ContainsKey(full))
            {
                return;
            }

            if (seen.TryGetValue(full, out var existing))
            {
                // Preserve API facts from the first observation — do NOT reset them to empty.
                seen[full] = new TypeFact
                {
                    FullName = existing.FullName,
                    Namespace = existing.Namespace,
                    Kind = existing.Kind,
                    Accessibility = existing.Accessibility,
                    IsStatic = existing.IsStatic,
                    IsSealed = existing.IsSealed,
                    IsAbstract = existing.IsAbstract,
                    IsInterface = existing.IsInterface,
                    IsRecord = existing.IsRecord,
                    IsValueType = existing.IsValueType,
                    IsDelegate = existing.IsDelegate,
                    IsEnum = existing.IsEnum,
                    Mockable = existing.Mockable,
                    UsedStatically = existing.UsedStatically || staticUse,
                    DependencyKind = existing.DependencyKind,
                    Usages = existing.Usages | usage,
                    BaseType = existing.BaseType,
                    AllBaseTypes = existing.AllBaseTypes,
                    RecommendedAbstraction = existing.RecommendedAbstraction,
                    RecommendedAbstractionPackage = existing.RecommendedAbstractionPackage,
                    RecommendationReason = existing.RecommendationReason,
                    Interfaces = existing.Interfaces,
                    Constructors = existing.Constructors,
                    PublicMethods = existing.PublicMethods,
                    VirtualMemberCount = existing.VirtualMemberCount,
                    MemberCount = existing.MemberCount
                };
                return;
            }

            var abstraction = ResolveAbstraction(named);
            seen[full] = new TypeFact
            {
                FullName = full,
                Namespace = named.ContainingNamespace?.ToDisplayString() ?? "",
                Kind = KindOf(named),
                Accessibility = named.DeclaredAccessibility.ToString(),
                IsStatic = named.IsStatic,
                IsSealed = named.IsSealed,
                IsAbstract = named.IsAbstract,
                IsInterface = named.TypeKind == TypeKind.Interface,
                IsRecord = named.IsRecord,
                IsValueType = named.IsValueType,
                IsDelegate = named.TypeKind == TypeKind.Delegate,
                IsEnum = named.TypeKind == TypeKind.Enum,
                Mockable = ClassMockability(named),
                UsedStatically = staticUse,
                DependencyKind = ClassifyDependencyKind(named),
                Usages = usage,
                BaseType = named.BaseType?.ToDisplayString(FqFormat) ?? "",
                AllBaseTypes = new List<string>(),
                RecommendedAbstraction = abstraction.Abstraction,
                RecommendedAbstractionPackage = abstraction.Package,
                RecommendationReason = abstraction.Reason,
                Interfaces = GetImplementedInterfaces(named),
                Constructors = GetPublicInstanceConstructors(named),
                PublicMethods = GetPublicMethodSignatures(named),
                VirtualMemberCount = named.GetMembers().Count(m => m.IsVirtual || m.IsAbstract || m.IsOverride),
                MemberCount = named.GetMembers().Length
            };
        }

        foreach (var syntaxRef in root.DeclaringSyntaxReferences)
        {
            if (syntaxRef.GetSyntax() is not MethodDeclarationSyntax decl)
            {
                continue;
            }

            var model = compilation.GetSemanticModel(decl.SyntaxTree);
            if (model.GetOperation(decl) is not IMethodBodyOperation body)
            {
                continue;
            }

            foreach (var op in body.Descendants())
            {
                switch (op)
                {
                    case IInvocationOperation inv:
                        Add(inv.TargetMethod.ContainingType, IsBlockingStaticUse(inv.TargetMethod), UsageKind.Call);
                        Add(inv.TargetMethod.ReturnType as INamedTypeSymbol, false, UsageKind.Call);
                        if (inv.Instance?.Type is INamedTypeSymbol instType)
                        {
                            Add(instType, false, UsageKind.Call);
                        }

                        break;

                    case IObjectCreationOperation oc:
                        Add(oc.Type, false, UsageKind.Create);
                        break;

                    case IFieldReferenceOperation fr:
                        Add(fr.Field.ContainingType, IsBlockingStaticUse(fr.Field), UsageKind.Read);
                        Add(fr.Field.Type as INamedTypeSymbol, false, UsageKind.Read);
                        if (!fr.Field.IsStatic && SymbolEqualityComparer.Default.Equals(fr.Field.ContainingType, root.ContainingType) &&
                            IsFieldCreatedInternally(fr.Field, compilation))
                        {
                            var fieldTypeName = (fr.Field.Type as INamedTypeSymbol)?.OriginalDefinition.ToDisplayString(FqFormat);
                            if (!string.IsNullOrEmpty(fieldTypeName))
                            {
                                instanceFieldTypes.Add(fieldTypeName!);
                            }
                        }

                        break;

                    case IPropertyReferenceOperation pr:
                        Add(pr.Property.ContainingType, IsBlockingStaticUse(pr.Property), UsageKind.Read);
                        Add(pr.Property.Type as INamedTypeSymbol, false, UsageKind.Read);
                        break;

                    case IParameterReferenceOperation par:
                        Add(par.Parameter.Type as INamedTypeSymbol, false, UsageKind.Read);
                        break;

                    case ILocalReferenceOperation lr:
                        Add(lr.Local.Type as INamedTypeSymbol, false, UsageKind.Read);
                        break;

                    case IVariableDeclaratorOperation vd:
                        Add(vd.Symbol.Type as INamedTypeSymbol, false, UsageKind.Read);
                        break;

                    case IAwaitOperation aw:
                        Add(aw.Operation.Type as INamedTypeSymbol, false, UsageKind.Await);
                        break;
                }
            }
        }

        var ordered = seen.Values.OrderBy(t => t.FullName, StringComparer.Ordinal).ToList();

        return (ordered, instanceFieldTypes);
    }

    /// <summary>
    /// Returns true when the field is assigned from an object creation (<c>new T(...)</c> / <c>new(...)</c>) in its
    /// initializer or in a constructor of its containing type. Fields assigned from constructor parameters are injected.
    /// </summary>
    private static bool IsFieldCreatedInternally(IFieldSymbol field, Compilation compilation)
    {
        foreach (var syntaxRef in field.DeclaringSyntaxReferences)
        {
            if (syntaxRef.GetSyntax() is VariableDeclaratorSyntax { Initializer: { } initializer } &&
                IsObjectCreation(initializer.Value))
            {
                return true;
            }
        }

        foreach (var ctor in field.ContainingType.InstanceConstructors)
        {
            foreach (var syntaxRef in ctor.DeclaringSyntaxReferences)
            {
                if (syntaxRef.GetSyntax() is not ConstructorDeclarationSyntax ctorDecl)
                {
                    continue;
                }

                SemanticModel? model = null;
                foreach (var assignment in ctorDecl.DescendantNodes().OfType<AssignmentExpressionSyntax>())
                {
                    if (!IsObjectCreation(assignment.Right))
                    {
                        continue;
                    }

                    model ??= compilation.GetSemanticModel(ctorDecl.SyntaxTree);
                    if (SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(assignment.Left).Symbol, field))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static bool IsObjectCreation(ExpressionSyntax expression)
    {
        while (expression is ParenthesizedExpressionSyntax parenthesized)
        {
            expression = parenthesized.Expression;
        }

        return expression is BaseObjectCreationExpressionSyntax;
    }

    /// <summary>Accessibility of the symbol narrowed by all of its containing types.</summary>
    private static Accessibility GetEffectiveAccessibility(ISymbol symbol)
    {
        var result = symbol.DeclaredAccessibility;
        for (var type = symbol.ContainingType; type is not null; type = type.ContainingType)
        {
            result = NarrowAccessibility(result, type.DeclaredAccessibility);
        }

        return result;
    }

    private static Accessibility NarrowAccessibility(Accessibility a, Accessibility b)
    {
        if (a == b)
        {
            return a;
        }

        if ((a == Accessibility.Protected && b == Accessibility.Internal) || (a == Accessibility.Internal && b == Accessibility.Protected))
        {
            return Accessibility.ProtectedAndInternal;
        }

        return AccessibilityRank(a) <= AccessibilityRank(b) ? a : b;
    }

    private static int AccessibilityRank(Accessibility accessibility)
    {
        return accessibility switch
        {
            Accessibility.Private => 0,
            Accessibility.ProtectedAndInternal => 1,
            Accessibility.Protected => 2,
            Accessibility.Internal => 2,
            Accessibility.ProtectedOrInternal => 3,
            _ => 4
        };
    }

    private static (string Text, bool IsDirectlyTestable, List<string> Blockers) EvaluateTestability(MethodFact method,
        List<TypeFact> types, HashSet<string> instanceFieldTypes, Accessibility effectiveAccessibility)
    {
        var blockers = new List<string>();

        if (method.Accessibility is "Private" or "Protected" or "ProtectedAndInternal")
        {
            blockers.Add($"Method is '{method.Accessibility}' and cannot be called directly.");
        }
        else if (effectiveAccessibility is Accessibility.Private or Accessibility.Protected or Accessibility.ProtectedAndInternal)
        {
            blockers.Add($"Method is '{method.Accessibility}' but its containing type limits the effective accessibility to " +
                         $"'{effectiveAccessibility}'; it cannot be called directly.");
        }

        if (method.IsAsyncVoid)
        {
            blockers.Add("Method is 'async void' and cannot be awaited.");
        }

        var containingTypeName = method.ContainingType?.FullName;
        foreach (var t in types.Where(t => t.UsedStatically)
                     .Where(t => !string.Equals(t.FullName, containingTypeName, StringComparison.Ordinal)).Where(IsRealStaticBlocker))
        {
            blockers.Add($"Static dependency on '{t.FullName}'.");
        }

        foreach (var fullName in instanceFieldTypes)
        {
            if (string.Equals(fullName, containingTypeName, StringComparison.Ordinal))
            {
                continue;
            }

            var t = types.FirstOrDefault(x => x.FullName == fullName);
            if (t == null)
            {
                continue;
            }

            if (t.IsInterface || t.IsAbstract || t.IsStatic)
            {
                continue;
            }

            if (t.IsValueType || t.IsEnum || t.IsDelegate)
            {
                continue;
            }

            if (t.Namespace.StartsWith("System", StringComparison.Ordinal))
            {
                continue;
            }

            blockers.Add($"Concrete dependency '{fullName}' is created internally.");
        }

        var isTestable = blockers.Count == 0;
        var text = isTestable ? "Directly testable." : "NOT directly testable: " + string.Join(" | ", blockers);
        return (text, isTestable, blockers);
    }

    private static bool IsRealStaticBlocker(TypeFact type)
    {
        return StaticApiAbstractions.ContainsKey(type.FullName);
    }

    private static (List<string> SourceRefactoring, List<string> TestStrategy) BuildRecommendations(MethodFact method, List<TypeFact> types,
        HashSet<string> instanceFieldTypes)
    {
        var sourceRefactoring = new List<string>();
        var testStrategy = new List<string>();

        if (method.Accessibility is "Private" or "Protected")
        {
            sourceRefactoring.Add("Make method 'internal' and add InternalsVisibleTo.");
        }

        if (method.IsAsyncVoid)
        {
            sourceRefactoring.Add("Change 'async void' to 'async Task'.");
        }

        foreach (var t in types.Where(t => t.UsedStatically && IsRealStaticBlocker(t)))
        {
            if (!string.IsNullOrEmpty(t.RecommendedAbstraction))
            {
                sourceRefactoring.Add(t.RecommendedAbstractionPackage is null
                    ? $"Inject '{t.RecommendedAbstraction}' instead of static '{t.FullName}'."
                    : $"Inject '{t.RecommendedAbstraction}' (package '{t.RecommendedAbstractionPackage}') instead of static '{t.FullName}'.");
            }
        }

        var nonInjectable = types.Where(t => instanceFieldTypes.Contains(t.FullName))
            .Where(t => !t.IsInterface && !t.IsAbstract && !t.IsStatic)
            .Where(t => !t.Namespace.StartsWith("System", StringComparison.Ordinal)).ToList();

        if (nonInjectable.Count > 0)
        {
            sourceRefactoring.Add("Use constructor injection for: " + string.Join(", ", nonInjectable.Select(t => t.FullName)));
        }

        if (method.HasCancellationToken)
        {
            testStrategy.Add("Cover cancellation with CancellationToken.None and a cancelled token.");
        }

        if (method.ReturnsTask)
        {
            testStrategy.Add("Test method must be 'async Task' and await the result.");
        }

        if (method.IsStatic && method.Accessibility == "Public")
        {
            testStrategy.Add("Method is a public static entry point; call it directly and assert the result.");
        }

        return (sourceRefactoring.Distinct().ToList(), testStrategy.Distinct().ToList());
    }

    private static (string Abstraction, string? Package, string Reason) ResolveAbstraction(INamedTypeSymbol type)
    {
        var full = type.OriginalDefinition.ToDisplayString(FqFormat);
        if (StaticApiAbstractions.TryGetValue(full, out var mapped))
        {
            return (mapped.Abstraction, mapped.Package, $"static API '{full}'");
        }

        if (type.IsStatic)
        {
            return ("", null, "static type - cannot be mocked.");
        }

        return ("", null, "");
    }

    private static string KindOf(INamedTypeSymbol type)
    {
        return type.TypeKind switch
        {
            TypeKind.Class => type.IsRecord ? "Record" : "Class",
            TypeKind.Interface => "Interface",
            TypeKind.Struct => type.IsRecord ? "RecordStruct" : "Struct",
            TypeKind.Enum => "Enum",
            TypeKind.Delegate => "Delegate",
            _ => type.TypeKind.ToString()
        };
    }

    private static DependencyKind ClassifyDependencyKind(INamedTypeSymbol type)
    {
        if (type.TypeKind == TypeKind.Interface)
        {
            return DependencyKind.Interface;
        }

        if (type.TypeKind == TypeKind.Delegate)
        {
            return DependencyKind.Delegate;
        }

        if (type.TypeKind == TypeKind.Enum)
        {
            return DependencyKind.Enum;
        }

        if (type.IsStatic)
        {
            return DependencyKind.StaticClass;
        }

        if (type.IsAbstract)
        {
            return DependencyKind.AbstractClass;
        }

        if (type.IsSealed)
        {
            return DependencyKind.SealedClass;
        }

        if (type.IsValueType)
        {
            return DependencyKind.Struct;
        }

        if (type.SpecialType != SpecialType.None)
        {
            return DependencyKind.Primitive;
        }

        if (type.TypeKind == TypeKind.Class)
        {
            return DependencyKind.ConcreteClass;
        }

        return DependencyKind.Unknown;
    }

    private static string ClassMockability(INamedTypeSymbol type)
    {
        if (type.TypeKind == TypeKind.Interface)
        {
            return "Yes (interface)";
        }

        if (type.IsStatic)
        {
            return "No (static)";
        }

        if (type.IsSealed)
        {
            return "No (sealed)";
        }

        if (type.IsAbstract)
        {
            return "Yes (abstract)";
        }

        var virtualCount = type.GetMembers().Count(m => m.IsVirtual || m.IsAbstract || m.IsOverride);
        return virtualCount == 0 ? "No (no virtual members)" : "Limited (virtual members exist)";
    }

    private static string ResolveDocumentName(string? requestedName, SyntaxTree tree)
    {
        if (!string.IsNullOrWhiteSpace(requestedName))
        {
            return requestedName!;
        }

        var fromPath = Path.GetFileName(tree.FilePath);
        return string.IsNullOrEmpty(fromPath) ? "(unnamed)" : fromPath;
    }

    private static bool MatchesDocumentPath(string? treePath, string documentName)
    {
        if (string.IsNullOrEmpty(treePath))
        {
            return false;
        }

        if (documentName.IndexOfAny(new[] { '/', '\\' }) < 0)
        {
            // Plain file name: exact match only (Order.cs must not match PurchaseOrder.cs).
            return string.Equals(Path.GetFileName(treePath), documentName, StringComparison.OrdinalIgnoreCase);
        }

        // Path given: full-path equality, or a relative path that matches on a directory boundary.
        var normalizedTree = NormalizePath(treePath!);
        var normalizedDoc = NormalizePath(documentName);
        if (Path.IsPathRooted(documentName))
        {
            return string.Equals(normalizedTree, normalizedDoc, StringComparison.OrdinalIgnoreCase);
        }

        return string.Equals(normalizedTree, normalizedDoc, StringComparison.OrdinalIgnoreCase) ||
               normalizedTree.EndsWith("/" + normalizedDoc, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizePath(string path)
    {
        if (Path.IsPathRooted(path))
        {
            try
            {
                path = Path.GetFullPath(path);
            }
            catch
            {
                // Keep the textual path when it cannot be normalized.
            }
        }

        var normalized = path.Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized.Substring(2);
        }

        return normalized;
    }

    private static (SyntaxTree Tree, MethodDeclarationSyntax Method)? FindMethodAcrossTrees(Compilation compilation, string methodName,
        string? documentName, CancellationToken ct)
    {
        foreach (var tree in compilation.SyntaxTrees)
        {
            ct.ThrowIfCancellationRequested();
            if (!string.IsNullOrWhiteSpace(documentName) && !MatchesDocumentPath(tree.FilePath, documentName!))
            {
                continue;
            }

            var root = tree.GetRoot(ct);
            var candidates = root.DescendantNodes().OfType<MethodDeclarationSyntax>().Where(m => m.Identifier.Text == methodName).ToList();

            if (candidates.Count == 0)
            {
                continue;
            }

            var preferred = candidates.FirstOrDefault(m =>
                m.Modifiers.Any(t => t.IsKind(SyntaxKind.PublicKeyword)) && m.TypeParameterList == null) ?? candidates[0];

            return (tree, preferred);
        }

        return null;
    }

#if !NETSTANDARD2_0
    private static IReadOnlyDictionary<string, string> MsBuildProperties { get; } =
    new Dictionary<string, string>
    {
        ["DesignTimeBuild"] = "true",
        ["CheckForSystemRuntimeDependency"] = "true"
    };

    private static MSBuildWorkspace CreateMsBuildWorkspace()
{
    var properties = new Dictionary<string, string>(MsBuildProperties);
    return MSBuildWorkspace.Create(properties);
}
#endif
}