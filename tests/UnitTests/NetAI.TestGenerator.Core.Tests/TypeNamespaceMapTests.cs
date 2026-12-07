using NetAI.TestGenerator.Core.Models.Enums;
using NetAI.TestGenerator.Core.Services;
using Xunit;

namespace NetAI.TestGenerator.Core.Tests;

public class TypeNamespaceMapTests
{
    [Theory]
    [InlineData("Fact", TestFramework.xUnit, "Xunit")]
    [InlineData("Fact", TestFramework.NUnit, null)]
    [InlineData("Assert", TestFramework.NUnit, "NUnit.Framework")]
    [InlineData("TestMethod", TestFramework.MSTest, "Microsoft.VisualStudio.TestTools.UnitTesting")]
    public void Map_TestTypes_OnlyForConfiguredFramework(string typeName, TestFramework framework, string? expected)
    {
        Assert.Equal(expected, TypeNamespaceMap.Map(typeName, framework, MockFramework.Unknown));
    }

    [Theory]
    [InlineData("Mock", MockFramework.Moq, "Moq")]
    [InlineData("Mock", MockFramework.NSubstitute, null)]
    [InlineData("Substitute", MockFramework.NSubstitute, "NSubstitute")]
    public void Map_MockTypes_OnlyForConfiguredFramework(string typeName, MockFramework mock, string? expected)
    {
        Assert.Equal(expected, TypeNamespaceMap.Map(typeName, TestFramework.xUnit, mock));
    }

    [Theory]
    [InlineData("Comparer", "System.Collections.Generic")]
    [InlineData("EqualityComparer", "System.Collections.Generic")]
    [InlineData("StringBuilder", "System.Text")]
    [InlineData("BindingFlags", "System.Reflection")]
    [InlineData("Guid", "System")]
    [InlineData("SomethingUnknown", null)]
    public void Map_BclTypes(string typeName, string? expected)
    {
        Assert.Equal(expected, TypeNamespaceMap.Map(typeName, TestFramework.xUnit, MockFramework.Unknown));
    }
}
