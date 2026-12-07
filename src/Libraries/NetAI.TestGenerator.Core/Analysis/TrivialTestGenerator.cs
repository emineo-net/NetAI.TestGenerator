using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NetAI.TestGenerator.Core.Models.Enums;

namespace NetAI.TestGenerator.Core.Analysis;

internal static class TrivialTestGenerator
{
    /// <summary>Generates a test snippet when method behavior is statically known.</summary>
    public static Result TryGenerate(MethodDeclarationSyntax method, IMethodSymbol symbol, SemanticModel model,
        TestFrameworkProfile profile, bool requiresSta)
    {
        if (method.ParameterList.Parameters.Count > 0)
        {
            return new Result(null, false);
        }

        if (!CanBuildSimpleTest(symbol))
        {
            return new Result(null, false);
        }

        var expressionBody = method.ExpressionBody;
        var body = method.Body;

        if (expressionBody is not null)
        {
            if (expressionBody.Expression is ThrowExpressionSyntax throwExpr)
            {
                return HandleThrow(symbol, throwExpr.Expression, model, profile, requiresSta);
            }

            var constant = model.GetConstantValue(expressionBody.Expression);
            if (constant.HasValue)
            {
                return new Result(BuildConstantReturnTest(symbol, constant.Value, profile, requiresSta), false);
            }

            return new Result(null, false);
        }

        if (body is null)
        {
            return new Result(null, false);
        }

        if (body.Statements.Count == 0 && symbol.ReturnsVoid)
        {
            return new Result(BuildEmptyVoidTest(symbol, profile, requiresSta), false);
        }

        if (body.Statements.Count != 1)
        {
            return new Result(null, false);
        }

        var statement = body.Statements[0];

        if (statement is ThrowStatementSyntax throwStmt && throwStmt.Expression is not null)
        {
            return HandleThrow(symbol, throwStmt.Expression, model, profile, requiresSta);
        }

        if (statement is ReturnStatementSyntax returnStmt && returnStmt.Expression is not null)
        {
            var constant = model.GetConstantValue(returnStmt.Expression);
            if (constant.HasValue)
            {
                return new Result(BuildConstantReturnTest(symbol, constant.Value, profile, requiresSta), false);
            }
        }

        return new Result(null, false);
    }

    /// <summary>
    /// Only plain synchronous, non-generic methods on non-generic, top-level types can get a template test. Instance methods
    /// additionally need a concrete type with a public parameterless constructor, because the snippet uses <c>new T()</c>.
    /// </summary>
    private static bool CanBuildSimpleTest(IMethodSymbol symbol)
    {
        var type = symbol.ContainingType;
        if (type is null || type.ContainingType is not null)
        {
            return false;
        }

        // The snippet calls the method directly; private/protected members would fail with CS0122.
        // Those methods are left to the AI path, which can use the Reflection strategy.
        if (!IsCallableFromTestProject(symbol.DeclaredAccessibility) || !IsCallableFromTestProject(type.DeclaredAccessibility))
        {
            return false;
        }

        if (symbol.IsAsync || UnitTestSkeletonGenerator.IsTaskLike(symbol.ReturnType))
        {
            return false;
        }

        if (symbol.IsGenericMethod || UnitTestSkeletonGenerator.IsGenericOrNestedInGeneric(type))
        {
            return false;
        }

        if (symbol.IsStatic)
        {
            return true;
        }

        if (type.IsAbstract || type.IsStatic || type.TypeKind is not (TypeKind.Class or TypeKind.Struct))
        {
            return false;
        }

        return type.InstanceConstructors.Any(c => c.Parameters.Length == 0 && c.DeclaredAccessibility == Accessibility.Public);
    }

    private static Result HandleThrow(IMethodSymbol symbol, ExpressionSyntax throwExpression, SemanticModel model,
        TestFrameworkProfile profile, bool requiresSta)
    {
        // Only `throw new X(...)` / `throw new(...)` reveals the exact exception type; anything else is left to the LLM.
        if (throwExpression is not BaseObjectCreationExpressionSyntax creation)
        {
            return new Result(null, false);
        }

        var exceptionType = model.GetTypeInfo(creation).Type;
        if (exceptionType is null || exceptionType.TypeKind == TypeKind.Error)
        {
            return new Result(null, false);
        }

        if (exceptionType.Name is "NotImplementedException" or "NotSupportedException")
        {
            return new Result(null, true);
        }

        var exceptionTypeName = exceptionType.ToDisplayString(
            SymbolDisplayFormat.FullyQualifiedFormat.WithGlobalNamespaceStyle(SymbolDisplayGlobalNamespaceStyle.Omitted));

        return new Result(BuildThrowTest(symbol, exceptionTypeName, profile, requiresSta), false);
    }

    private static string BuildConstantReturnTest(IMethodSymbol symbol, object? constantValue, TestFrameworkProfile profile,
        bool requiresSta)
    {
        var className = symbol.ContainingType.Name;
        var testClassName = className + "Tests";
        var testMethodName = $"{symbol.Name}_WhenCalled_ShouldReturnExpected";
        var literal = FormatConstant(constantValue, symbol.ReturnType);

        var sutCall = symbol.IsStatic ? $"{className}.{symbol.Name}()" : $"_sut.{symbol.Name}()";

        var assertion = profile.UseFluentAssertions
            ? $"result.Should().Be({literal});"
            : profile.Test switch
            {
                TestFramework.NUnit => $"Assert.That(result, Is.EqualTo({literal}));",
                TestFramework.MSTest => $"Assert.AreEqual({literal}, result);",
                _ => $"Assert.Equal({literal}, result);"
            };

        return BuildClassSnippet(className, testClassName, symbol.ContainingNamespace, profile, requiresSta, null,
            profile.FactAttribute(requiresSta), testMethodName, "public void " + testMethodName + "()",
            $"        var result = {sutCall};\n        {assertion}", symbol.IsStatic);
    }

    private static string BuildThrowTest(IMethodSymbol symbol, string? exceptionTypeName, TestFrameworkProfile profile, bool requiresSta)
    {
        var className = symbol.ContainingType.Name;
        var testClassName = className + "Tests";
        var testMethodName = $"{symbol.Name}_WhenCalled_ShouldThrow";
        var target = exceptionTypeName ?? "Exception";

        var sutCall = symbol.IsStatic ? $"{className}.{symbol.Name}" : $"_sut.{symbol.Name}";

        var assertion = profile.UseFluentAssertions
            ? $"act.Should().Throw<{target}>();"
            : profile.Test switch
            {
                TestFramework.NUnit => $"Assert.Throws<{target}>(() => act());",
                TestFramework.MSTest => $"Assert.ThrowsException<{target}>(act);",
                _ => $"Assert.Throws<{target}>(act);"
            };

        var body = $"        Action act = () => {sutCall}();\n" + $"        {assertion}";

        var usingsOverride = new[] { "System" };

        return BuildClassSnippet(className, testClassName, symbol.ContainingNamespace, profile, requiresSta, null,
            profile.FactAttribute(requiresSta), testMethodName, "public void " + testMethodName + "()", body, symbol.IsStatic,
            usingsOverride);
    }

    private static string BuildEmptyVoidTest(IMethodSymbol symbol, TestFrameworkProfile profile, bool requiresSta)
    {
        var className = symbol.ContainingType.Name;
        var testClassName = className + "Tests";
        var testMethodName = $"{symbol.Name}_WhenCalled_ShouldNotThrow";

        var sutCall = symbol.IsStatic ? $"{className}.{symbol.Name}" : $"_sut.{symbol.Name}";

        var assertion = profile.UseFluentAssertions
            ? "act.Should().NotThrow();"
            : profile.Test switch
            {
                TestFramework.NUnit => "Assert.DoesNotThrow(() => act());",
                // MSTest has no DoesNotThrow: an unexpected exception fails the test by itself.
                TestFramework.MSTest => "act();",
                _ => "Assert.Null(Record.Exception(act));"
            };

        var body = $"        Action act = () => {sutCall}();\n" + $"        {assertion}";

        var usingsOverride = new[] { "System" };

        return BuildClassSnippet(className, testClassName, symbol.ContainingNamespace, profile, requiresSta, null,
            profile.FactAttribute(requiresSta), testMethodName, "public void " + testMethodName + "()", body, symbol.IsStatic,
            usingsOverride);
    }

    private static string BuildClassSnippet(string sutClassName, string testClassName, INamespaceSymbol containingNamespace,
        TestFrameworkProfile profile, bool requiresSta, string? extraMembers, string methodAttributes, string methodName,
        string methodSignature, string methodBody, bool isStaticSut, string[]? additionalUsingNamespaces = null)
    {
        var ns = containingNamespace.IsGlobalNamespace ? "YourProject.UnitTests" : containingNamespace.ToDisplayString() + ".UnitTests";

        var usingNamespaces = new List<string>(profile.RequiredNamespaces());
        if (additionalUsingNamespaces is not null)
        {
            foreach (var extrnsa in additionalUsingNamespaces)
            {
                if (!usingNamespaces.Contains(extrnsa, StringComparer.Ordinal))
                {
                    usingNamespaces.Add(extrnsa);
                }
            }
        }

        var usings = string.Join(Environment.NewLine, usingNamespaces.Select(u => $"using {u};"));

        var classAttribute = profile.ClassAttribute is { } ca ? ca + Environment.NewLine : string.Empty;

        var sutBlock = isStaticSut
            ? string.Empty
            : $@"    private readonly {sutClassName} _sut;

    public {testClassName}()
    {{
        _sut = new {sutClassName}();
    }}

";

        var extra = string.IsNullOrWhiteSpace(extraMembers) ? string.Empty : extraMembers;

        return $@"{usings}

namespace {ns};

{classAttribute}public class {testClassName}
{{
{sutBlock}{extra}    {methodAttributes}
    {methodSignature}
    {{
{methodBody}
    }}
}}";
    }

    private static bool IsCallableFromTestProject(Accessibility accessibility) =>
        accessibility is Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal;

    private static string FormatConstant(object? value, ITypeSymbol returnType)
    {
        if (value is null)
        {
            return "null";
        }

        if (returnType.TypeKind == TypeKind.Enum && returnType is INamedTypeSymbol enumType)
        {
            foreach (var member in enumType.GetMembers().OfType<IFieldSymbol>())
            {
                if (member.HasConstantValue && Equals(member.ConstantValue, value))
                {
                    return $"{enumType.Name}.{member.Name}";
                }
            }

            // Parenthesized so that a negative value is a cast, not a subtraction: (Kind)(-1).
            return $"({enumType.Name})({Convert.ToString(value, CultureInfo.InvariantCulture)})";
        }

        return value switch
        {
            bool b => b ? "true" : "false",
            string s => SymbolDisplay.FormatLiteral(s, quote: true),
            char c => SymbolDisplay.FormatLiteral(c, quote: true),
            double d when double.IsNaN(d) => "double.NaN",
            double d when double.IsPositiveInfinity(d) => "double.PositiveInfinity",
            double d when double.IsNegativeInfinity(d) => "double.NegativeInfinity",
            float f when float.IsNaN(f) => "float.NaN",
            float f when float.IsPositiveInfinity(f) => "float.PositiveInfinity",
            float f when float.IsNegativeInfinity(f) => "float.NegativeInfinity",
            double d => d.ToString("R", CultureInfo.InvariantCulture) + "d",
            float f => f.ToString("R", CultureInfo.InvariantCulture) + "f",
            decimal m => m.ToString(CultureInfo.InvariantCulture) + "m",
            long l => l.ToString(CultureInfo.InvariantCulture) + "L",
            ulong ul => ul.ToString(CultureInfo.InvariantCulture) + "UL",
            uint ui => ui.ToString(CultureInfo.InvariantCulture) + "U",
            int i => i.ToString(CultureInfo.InvariantCulture),
            short sh => sh.ToString(CultureInfo.InvariantCulture),
            byte by => by.ToString(CultureInfo.InvariantCulture),
            _ => value.ToString() ?? "default"
        };
    }

    /// <summary>Contains a trivial test snippet and whether generation should be skipped.</summary>
    public sealed record Result(string? TestSnippet, bool ShouldSkipEntirely);
}