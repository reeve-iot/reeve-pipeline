using System.Diagnostics;
using System.Text.RegularExpressions;
using AwesomeAssertions;

namespace Reeve.Pipeline.Tests;

public sealed partial class AotConsumerTests : IDisposable
{
    private static readonly TimeSpan PublishLimit = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan RunLimit = TimeSpan.FromMinutes(1);

    private readonly string _output = Directory.CreateTempSubdirectory("reeve-pipeline-aot-").FullName;

    [Fact]
    public async Task A_NativeAOT_consumer_publishes_without_warnings_and_walks_a_pipeline()
    {
        var project = FindProject();
        project.Should().NotBeNull("the repository root, with Reeve.Pipeline.slnx, is above the test binaries");

        var publish = await RunAsync(
            "dotnet",
            ["publish", project!, "-c", "Release", "-o", _output, "-nodeReuse:false", "-p:UseSharedCompilation=false"],
            PublishLimit);

        publish.ExitCode.Should().Be(0, "the publish must succeed:{0}{1}", Environment.NewLine, publish.Output);
        DiagnosticLine().Matches(publish.Output).Select(m => m.Value).Should().BeEmpty(
            "the library carries no trim or AOT warning into a NativeAOT application");

        var binary = Directory.EnumerateFiles(_output)
            .Single(f => Path.GetFileName(f) is "Reeve.Pipeline.AotConsumer" or "Reeve.Pipeline.AotConsumer.exe");

        var run = await RunAsync(binary, [], RunLimit);

        run.ExitCode.Should().Be(0, "the binary must run:{0}{1}", Environment.NewLine, run.Output);
        run.Output.ReplaceLineEndings("\n").Should().Be(ExpectedOutput);
    }

    public void Dispose() => Directory.Delete(_output, recursive: true);

    private const string ExpectedOutput =
        """
        native: dynamic-code=False
        forward: order=a,b,c results=Advanced,Waiting,Advanced,Completed state=Completed calls=a:up,b:up,b:up,c:up fingerprint=True
        compensation: results=Advanced,Advanced,Waiting,Advanced,Advanced,Compensated state=Compensated calls=a:up,b:up,c:up,c:down,b:down,a:down detail=no capacity
        irreversible: first=ship reason=the parcel has left the building results=Advanced,Advanced,Failed state=Failed refused=True refusal=stage 'ship' was irreversible once entered: the parcel has left the building
        definition-changed: result=DefinitionChanged sameFingerprint=False calls=2
        budget: results=Waiting,Waiting,Compensated,Compensated,Compensated state=Compensated
        invalid-definition: PipelineDefinitionException: The placements form a cycle; these stages can never run: b, c.
        value-type-context: first=Completed then=Completed detail=

        """;

    [GeneratedRegex(@"(?im)^.*\b(warning|error)\s+[A-Z]+\d+:.*$")]
    private static partial Regex DiagnosticLine();

    private static async Task<(int ExitCode, string Output)> RunAsync(
        string fileName, IReadOnlyList<string> arguments, TimeSpan limit)
    {
        var start = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en";
        start.Environment["DOTNET_NOLOGO"] = "1";
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";

        using var process = Process.Start(start)!;
        using var cancellation = new CancellationTokenSource(limit);
        var output = process.StandardOutput.ReadToEndAsync(cancellation.Token);
        var errors = process.StandardError.ReadToEndAsync(cancellation.Token);

        try
        {
            await process.WaitForExitAsync(cancellation.Token);
            return (process.ExitCode, await output + await errors);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }
    }

    private static string? FindProject()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Reeve.Pipeline.slnx")))
        {
            dir = dir.Parent;
        }

        return dir is null
            ? null
            : Path.Combine(dir.FullName, "tests", "Reeve.Pipeline.AotConsumer", "Reeve.Pipeline.AotConsumer.csproj");
    }
}
