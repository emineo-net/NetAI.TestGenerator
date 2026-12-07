using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace NetAI.TestGenerator.Core.Tests;

public class OrchestratorTests
{
    private const string GeneratedClass = """
                                          using Xunit;

                                          namespace NetAI.Generated.Tests
                                          {
                                              public class MainWindowTests
                                              {
                                                  [Fact]
                                                  public void TestButton_OnClick_ShouldBeSkipped() { }
                                              }
                                          }
                                          """;

    private static string InvokePrivate(TetsGeneratorOrchestrator orchestrator, string name, params object?[] args)
    {
        var method = typeof(TetsGeneratorOrchestrator).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);

        try
        {
            return (string)method.Invoke(orchestrator, args)!;
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            throw ex.InnerException;
        }
    }

    [Fact]
    public void PrepareValidationStructure_DoesNotNestIncomingNamespaceOrClass()
    {
        using var orchestrator = new TetsGeneratorOrchestrator();

        var code = InvokePrivate(orchestrator, "PrepareValidationStructure", "MainWindowTests", "My.Tests", GeneratedClass, null);

        var root = CSharpSyntaxTree.ParseText(code).GetCompilationUnitRoot();
        var ns = Assert.Single(root.DescendantNodes().OfType<BaseNamespaceDeclarationSyntax>());
        Assert.Equal("My.Tests", ns.Name.ToString());
        Assert.Single(root.DescendantNodes().OfType<ClassDeclarationSyntax>(), c => c.Identifier.ValueText == "MainWindowTests");
        Assert.Single(root.DescendantNodes().OfType<MethodDeclarationSyntax>(),
            m => m.Identifier.ValueText == "TestButton_OnClick_ShouldBeSkipped");
        Assert.DoesNotContain(root.GetDiagnostics(), d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void PrepareValidationStructure_RejectsCodeWithoutMethod()
    {
        using var orchestrator = new TetsGeneratorOrchestrator();

        var ex = Assert.Throws<InvalidOperationException>(() =>
            InvokePrivate(orchestrator, "PrepareValidationStructure", "MainWindowTests", null, "// nothing here", null));

        Assert.Contains("does not contain a test method", ex.Message);
    }

    [Fact]
    public void ExtractTestClass_KeepsNamespaceAndClass()
    {
        var response = $"Here is the test:\n```csharp\n{GeneratedClass}\n```";

        var extracted = TetsGeneratorOrchestrator.ExtractTestClass(response);

        Assert.Contains("using Xunit;", extracted);
        Assert.Contains("namespace NetAI.Generated.Tests", extracted);
        Assert.Contains("class MainWindowTests", extracted);
        Assert.DoesNotContain("Here is the test", extracted);
        Assert.DoesNotContain(CSharpSyntaxTree.ParseText(extracted).GetDiagnostics(), d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void MergeCollectedTestClasses_DropsIdenticalAndRenamesConflictingTests()
    {
        using var orchestrator = new TetsGeneratorOrchestrator();
        const string existing = """
                                using Xunit;
                                public class CalcTests
                                {
                                    [Fact]
                                    public void Add_Works() { Assert.Equal(2, 1 + 1); }
                                }
                                """;
        const string conflicting = """
                                   using Xunit;
                                   public class CalcTests
                                   {
                                       [Fact]
                                       public void Add_Works() { Assert.Equal(3, 1 + 2); }
                                   }
                                   """;

        var merged = InvokePrivate(orchestrator, "MergeCollectedTestClasses", "CalcTests", "My.Tests",
            new List<string> { existing, existing, conflicting });

        var root = CSharpSyntaxTree.ParseText(merged).GetCompilationUnitRoot();
        var names = root.DescendantNodes().OfType<MethodDeclarationSyntax>().Select(m => m.Identifier.ValueText).ToList();
        Assert.Equal(new[] { "Add_Works", "Add_Works_2" }, names);
        Assert.Single(root.DescendantNodes().OfType<ClassDeclarationSyntax>());
        Assert.Single(root.Usings, u => u.Name!.ToString() == "Xunit");
    }
}
