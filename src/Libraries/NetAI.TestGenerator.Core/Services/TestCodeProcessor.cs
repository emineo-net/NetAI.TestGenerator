using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Formatting;
using NetAI.TestGenerator.Core.Models.Enums;

namespace NetAI.TestGenerator.Core.Services;

/// <summary>Prepares generated test classes and retries compilation after safe missing-using fixes.</summary>
public class TestCodeProcessor
{
    private const int MaxFixIterations = 5;

    private readonly TestCodeBeautifier _beautifier;

    private readonly ICompilerService _compilerService;

    private readonly AdhocWorkspace _workspace;

    /// <summary>Creates a processor that uses the supplied compiler for validation.</summary>
    public TestCodeProcessor(ICompilerService compilerService)
    {
        _compilerService = compilerService ?? throw new ArgumentNullException(nameof(compilerService));

        _workspace = new AdhocWorkspace();
        _beautifier = new TestCodeBeautifier();
    }

    /// <summary>Formats a test class, adds required usings, and applies safe fixes for missing namespaces.</summary>
    public async Task<string> ProcessTestClassAsync(string sourceCode, TestFramework testFramework, MockFramework mockFramework,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceCode))
        {
            throw new ArgumentException("Source code must not be empty.", nameof(sourceCode));
        }

        var currentCode = await _beautifier.BeautifyAndAddUsingsAsync(sourceCode, testFramework, mockFramework, cancellationToken);

        var diagnostics = await _compilerService.CompileAndGetDiagnosticsAsync(currentCode, cancellationToken);

        var iteration = 0;
        while (iteration < MaxFixIterations && diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
        {
            iteration++;

            var tree = CSharpSyntaxTree.ParseText(currentCode, cancellationToken: cancellationToken);
            var root = (CompilationUnitSyntax)await tree.GetRootAsync(cancellationToken);

            var anyFixed = false;

            foreach (var error in diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error))
            {
                if (TryFixMissingUsing(root, error, testFramework, mockFramework, out var newRoot))
                {
                    root = newRoot;
                    anyFixed = true;
                }
            }

            if (!anyFixed)
            {
                break;
            }

            root = SortUsings(root);
            var doc = CreateDocumentFromRoot(root, cancellationToken);
            doc = await Formatter.FormatAsync(doc, cancellationToken: cancellationToken);
            root = (CompilationUnitSyntax)await doc.GetSyntaxRootAsync(cancellationToken);

            currentCode = root.ToFullString();

            diagnostics = await _compilerService.CompileAndGetDiagnosticsAsync(currentCode, cancellationToken);
        }

        return currentCode;
    }

    private static bool TryFixMissingUsing(CompilationUnitSyntax root, Diagnostic error, TestFramework testFramework,
        MockFramework mockFramework, out CompilationUnitSyntax updatedRoot)
    {
        updatedRoot = root;

        if (error.Severity != DiagnosticSeverity.Error)
        {
            return false;
        }

        if (error.Id != "CS0246" && error.Id != "CS0234" && error.Id != "CS0103")
        {
            return false;
        }

        var message = error.GetMessage();
        if (!TryExtractMissingName(error.Id, message, out var missingName))
        {
            return false;
        }

        missingName = NormalizeGenericName(missingName);

        var ns = MapTypeToNamespace(missingName, error.Id, testFramework, mockFramework);

        if (string.IsNullOrEmpty(ns))
        {
            return false;
        }

        if (HasUsing(root, ns))
        {
            return false;
        }

        var usingDirective = SyntaxFactory.UsingDirective(SyntaxFactory.ParseName(ns)).NormalizeWhitespace();

        updatedRoot = root.AddUsings(usingDirective);
        return true;
    }

    private static bool TryExtractMissingName(string errorId, string message, out string missingName)
    {
        missingName = string.Empty;
        if (string.IsNullOrWhiteSpace(message))
        {
            return false;
        }

        switch (errorId)
        {
            case "CS0246":
                {
                    var m = Regex.Match(message, @"type or namespace name '([^']+)' could not be found", RegexOptions.IgnoreCase);
                    if (m.Success)
                    {
                        missingName = m.Groups[1].Value;
                        return true;
                    }

                    break;
                }

            case "CS0234":
                {
                    var m = Regex.Match(message, @"type or namespace name '([^']+)' does not exist in the namespace '([^']+)'",
                        RegexOptions.IgnoreCase);
                    if (m.Success)
                    {
                        missingName = m.Groups[2].Value + "." + m.Groups[1].Value;
                        return true;
                    }

                    break;
                }

            case "CS0103":
                {
                    var m = Regex.Match(message, @"The name '([^']+)' does not exist in the current context", RegexOptions.IgnoreCase);
                    if (m.Success)
                    {
                        missingName = m.Groups[1].Value;
                        return true;
                    }

                    break;
                }
        }

        return false;
    }

    private static string? MapTypeToNamespace(string missingName, string errorId, TestFramework testFramework, MockFramework mockFramework)
    {
        // CS0234 means "Ns.Missing" does NOT exist; adding it as a using would only add another error.
        return errorId == "CS0234" ? null : TypeNamespaceMap.Map(missingName, testFramework, mockFramework);
    }

    private static string NormalizeGenericName(string name)
    {
        var idx = name.IndexOf('<');
        return idx >= 0 ? name.Substring(0, idx) : name;
    }

    private static bool HasUsing(CompilationUnitSyntax root, string namespaceName)
    {
        return root.Usings.Any(u => string.Equals(u.Name?.ToString(), namespaceName, StringComparison.Ordinal));
    }

    private static CompilationUnitSyntax SortUsings(CompilationUnitSyntax root)
    {
        var sorted = root.Usings.OrderBy(u => u.Name?.ToString(), StringComparer.Ordinal).Select(u => u.NormalizeWhitespace()).ToArray();

        return root.WithUsings(SyntaxFactory.List(sorted));
    }

    private Document CreateDocumentFromRoot(CompilationUnitSyntax root, CancellationToken cancellationToken)
    {
        var projectId = ProjectId.CreateNewId();
        var documentId = DocumentId.CreateNewId(projectId);

        var solution = _workspace.CurrentSolution.AddProject(projectId, "TestProject", "TestProject", LanguageNames.CSharp)
            .AddDocument(documentId, "TestClass.cs", root.ToFullString());

        return solution.GetDocument(documentId)!;
    }
}