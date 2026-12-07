# NetAI.TestGenerator

![License: MIT](https://img.shields.io/badge/license-MIT-yellow) ![.NET 10](https://img.shields.io/badge/.NET-10-512BD4) ![Status: stable](https://img.shields.io/badge/status-stable%20(1.1.0)-brightgreen)

Get unit tests for your C# code that already compile, written by an LLM, from your build or from one command.

You know which methods need tests, but writing them keeps losing to other work. Template generators produce tests that assert nothing. If you ask an LLM directly, you get invented types, wrong usings and code that does not build. NetAI.TestGenerator gives the model a fixed test skeleton and only keeps tests that compile.

<!-- SCREENSHOT: terminal running "netai generate" with the summary table (File / Status / Test project / Message) -->

## Example

Your project contains this class:

```csharp
public class Calculator
{
    public double Divide(double a, double b)
    {
        if (b == 0)
            throw new DivideByZeroException("Division by zero is not allowed.");
        return a / b;
    }
}
```

You run:

```powershell
netai generate src/MyApp/Calculator.cs
```

You get `tests/UnitTests/MyApp.Tests/CalculatorTests.cs`. If the test project does not exist yet, it is created. The new tests have already been compiled against your code. A typical result looks like this; the exact content depends on your model:

```csharp
[Fact]
public void Divide_ByZero_ThrowsDivideByZeroException()
{
    var sut = new Calculator();
    Action act = () => sut.Divide(1, 0);
    act.Should().Throw<DivideByZeroException>();
}
```

## What it does

- **Checks every method** and tells you if it can be tested directly, only through reflection, or needs refactoring first, and why.
- **Writes tests** for xUnit, NUnit or MSTest, with Moq, NSubstitute or FakeItEasy, and adds missing usings and NuGet packages.
- **Keeps only tests that compile**: build errors go back to the model for repair, and anything still broken is discarded.
- **Skips methods that already have tests**, so you can run it again at any time.
- **Runs on every build** if you want it to (NuGet package) or on demand (`netai` command line).

## Quick start (NuGet package)

You need the .NET 10 SDK, a `.sln` or `.slnx` file above your project, and an OpenAI-compatible LLM endpoint (a server that accepts `/v1/chat/completions` requests, for example Ollama, LM Studio or a hosted API).

1. Add the package to the project you want tests for:
   ```powershell
   dotnet add package NetAI.TestGenerator.Tasks
   ```
2. Build once. This creates `aisettings.json` next to your project:
   ```powershell
   dotnet build
   ```
3. In `aisettings.json`, point `aiConfiguration` at your model (example for a local Ollama server):
   ```json
   "aiConfiguration": { "baseUrl": "http://localhost:11434/", "model": "qwen2.5:14b", "temperature": 0.2 }
   ```
4. Build again. New tests appear in `tests/UnitTests/<YourProject>.Tests`:
   ```powershell
   dotnet build
   ```

To skip generation for a single build, use `dotnet build -p:TestGeneratorEnabled=false`.

## Command line (`netai`)

The CLI uses the same engine and the same `aisettings.json`. It is not on NuGet yet, so you install it from a clone of this repository (see "For developers"). Then:

```powershell
netai init src/MyApp                                    # create aisettings.json
netai analyse src/MyApp/Calculator.cs                   # what can be tested, and how?
netai generate src/MyApp/ --recursive --dry-run         # preview which files would be processed
netai generate --project src/MyApp/MyApp.csproj --json  # generate, machine-readable result
```

Use `--framework` and `--mocking` to override the settings, and `--prompt-only` to save the prompts and write the drafts without compiling. `netai generate --help` lists all options. The exit code is `0` only if every file succeeded, so you can use the CLI in CI.

## How it works

First the generator analyses your code with the C# compiler: signatures, dependencies, async patterns and whether WPF code needs an STA thread. From that it builds a test skeleton with the right usings, class, mocks and test attributes, and the model only writes the test bodies. Each test is then compiled in your real test project, failures go back to the model for repair, and only working tests are saved.

## Privacy & limitations

- The source code of each method under test, plus the surrounding class structure, is sent to the endpoint in `baseUrl`. With a local server nothing leaves your machine; with a hosted API your code goes to that provider.
- Put API keys in an environment variable (`"apiKeyEnvVar": "OPENAI_API_KEY"`), not in the file. `aisettings.json` is never copied to your build output.
- C# only. Your project needs a `.sln` or `.slnx` file in a parent folder.
- Test quality depends on the model. Read the generated tests before you rely on them.
- Generation calls the model for each method, so the first build of a large project can take a while.

## For developers

You need the .NET 10 SDK. The command-line tool runs on .NET 10, the MSBuild task on `netstandard2.0`.

```powershell
git clone https://github.com/emineo-net/NetAI.TestGenerator.git
cd NetAI.TestGenerator
dotnet build NetAI.TestGenerator.slnx
dotnet test NetAI.TestGenerator.slnx
```

Install the CLI from your clone:

```powershell
dotnet pack src/Libraries/NetAI.TestGenerator.Cli -c Release -o ./artifacts
dotnet tool install --global --add-source ./artifacts NetAI.TestGenerator.Cli
```

## License

[MIT](https://opensource.org/license/mit)
