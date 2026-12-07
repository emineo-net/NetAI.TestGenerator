using NetAI.TestGenerator.Core.Models.Enums;

namespace NetAI.TestGenerator.Core.Services;

/// <summary>
/// Maps a type name from a "type or name could not be found" compiler error to the namespace that provides it.
/// Shared by <see cref="TestCodeBeautifier"/> and <see cref="TestCodeProcessor"/>. Test and mocking types only map for the
/// configured framework: adding a using for another framework would not make the code compile.
/// </summary>
internal static class TypeNamespaceMap
{
    /// <summary>Returns the namespace for <paramref name="typeName"/> (without generic arguments), or <c>null</c> if unknown.</summary>
    public static string? Map(string typeName, TestFramework testFramework, MockFramework mockFramework)
    {
        switch (testFramework)
        {
            case TestFramework.xUnit:
                if (typeName is "Fact" or "Theory" or "InlineData" or "MemberData" or "ClassData" or "IClassFixture" or "ICollectionFixture"
                    or "Assert")
                {
                    return "Xunit";
                }

                if (typeName == "ITestOutputHelper")
                {
                    return "Xunit.Abstractions";
                }

                break;

            case TestFramework.NUnit:
                if (typeName is "Test" or "TestFixture" or "SetUp" or "TearDown" or "OneTimeSetUp" or "OneTimeTearDown" or "TestCase"
                    or "TestCaseSource" or "TestFixtureSetUp" or "TestFixtureTearDown" or "Assert" or "Ignore")
                {
                    return "NUnit.Framework";
                }

                break;

            case TestFramework.MSTest:
                if (typeName is "TestClass" or "TestMethod" or "TestInitialize" or "TestCleanup" or "ClassInitialize" or "ClassCleanup"
                    or "AssemblyInitialize" or "AssemblyCleanup" or "ExpectedException" or "DataTestMethod" or "DataRow" or "Assert"
                    or "Ignore")
                {
                    return "Microsoft.VisualStudio.TestTools.UnitTesting";
                }

                break;
        }

        switch (mockFramework)
        {
            case MockFramework.Moq:
                if (typeName is "Mock" or "It" or "Times" or "MockBehavior" or "MockRepository" or "MockSequence")
                {
                    return "Moq";
                }

                break;

            case MockFramework.NSubstitute:
                if (typeName is "Substitute" or "Arg" or "Received" or "Returns" or "CallInfo")
                {
                    return "NSubstitute";
                }

                break;

            case MockFramework.FakeItEasy:
                if (typeName is "A" or "Fake" or "FakeOptions")
                {
                    return "FakeItEasy";
                }

                break;
        }

        return typeName switch
        {
            "Task" or "ValueTask" or "TaskCompletionSource" => "System.Threading.Tasks",
            "CancellationToken" or "CancellationTokenSource" or "Interlocked" or "Monitor" => "System.Threading",
            "List" or "Dictionary" or "IEnumerable" or "IReadOnlyList" or "IReadOnlyDictionary" or "IDictionary" or "IList" or "HashSet"
                or "ISet" or "ICollection" or "IReadOnlyCollection" or "KeyValuePair" or "Queue" or "Stack"
                or "LinkedList" or "Comparer" or "EqualityComparer" => "System.Collections.Generic",
            "ConcurrentDictionary" or "ConcurrentQueue" or "ConcurrentBag" => "System.Collections.Concurrent",
            "ImmutableArray" or "ImmutableList" or "ImmutableDictionary" or "ImmutableHashSet" => "System.Collections.Immutable",
            "Regex" or "Match" or "MatchCollection" => "System.Text.RegularExpressions",
            "StringBuilder" or "Encoding" => "System.Text",
            "JsonSerializer" or "JsonDocument" or "JsonElement" or "JsonSerializerOptions" or "JsonNamingPolicy" => "System.Text.Json",
            "JObject" or "JToken" or "JArray" or "JValue" => "Newtonsoft.Json.Linq",
            "JsonConvert" => "Newtonsoft.Json",
            "XElement" or "XDocument" or "XAttribute" or "XName" => "System.Xml.Linq",
            "File" or "Directory" or "Path" or "Stream" or "FileStream" or "StreamReader" or "StreamWriter"
                or "MemoryStream" => "System.IO",
            "Debug" or "Trace" or "Stopwatch" or "Activity" or "DebuggerDisplayAttribute" => "System.Diagnostics",
            "BindingFlags" or "MemberInfo" or "MethodBase" or "MethodInfo" or "ConstructorInfo" or "PropertyInfo" or "FieldInfo"
                or "EventInfo" or "ParameterInfo" or "Assembly" or "Module" or "TargetException" or "TargetInvocationException"
                or "Binder" => "System.Reflection",
            "ILogger" or "ILoggerFactory" or "LogLevel" => "Microsoft.Extensions.Logging",
            "NullLogger" => "Microsoft.Extensions.Logging.Abstractions",
            "IOptions" or "IOptionsSnapshot" or "IOptionsMonitor" => "Microsoft.Extensions.Options",
            "IConfiguration" or "IConfigurationBuilder" => "Microsoft.Extensions.Configuration",
            "IServiceCollection" or "ServiceCollection" => "Microsoft.Extensions.DependencyInjection",
            "IServiceProvider" or "Guid" or "DateTime" or "DateTimeOffset" or "TimeSpan" or "Math" or "Console" or "Environment" or "Lazy"
                or "Func" or "Action" or "Predicate" or "ArgumentException" or "ArgumentNullException" or "InvalidOperationException"
                or "NotImplementedException" or "NotSupportedException" or "NullReferenceException" or "FormatException" or "IDisposable"
                or "Nullable" or "Tuple" or "Uri" or "Random" or "Convert" or "StringComparison" or "StringComparer" or "Exception"
                or "Object" or "Type" or "Array" or "Activator" or "IComparable" or "IEquatable"
                or "IFormattable" => "System",
            _ => null
        };
    }
}
