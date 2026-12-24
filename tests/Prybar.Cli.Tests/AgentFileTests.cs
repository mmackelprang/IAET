using System.CommandLine;
using System.Text.RegularExpressions;
using FluentAssertions;
using Prybar.Cli.Commands;
using Microsoft.Extensions.DependencyInjection;

namespace Prybar.Cli.Tests;

/// <summary>What the instructions for the agents and the guides say about the command line has to be true.</summary>
public sealed partial class AgentFileTests
{
    private static readonly RootCommand Root = CreateRoot();

    private static RootCommand CreateRoot()
    {
        var services = new ServiceCollection().BuildServiceProvider();
        return [ProjectCommand.Create(services), NativeCommand.Create(services), SpecCommand.Create(services), ExportCommand.Create(services), DoctorCommand.Create(services)];
    }

    private static string Read(string file) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Docs", file)).ReplaceLineEndings("\n");

    [Theory]
    [InlineData("agents/spec-writer.md")]
    [InlineData("agents/spec-critic.md")]
    public void Every_command_in_the_files_about_specifications_exists_with_its_options(string file)
    {
        var commands = CommandsIn(Read(file));

        commands.Should().NotBeEmpty();
        commands.Select(ProblemOf).OfType<string>().Should().BeEmpty();
    }

    [Theory]
    [InlineData("agents/lead-investigator.md")]
    [InlineData("agents/native-analyzer.md")]
    [InlineData("agents/report-assembler.md")]
    [InlineData("AGENTS.md")]
    [InlineData("README.md")]
    [InlineData("docs/user-guide.md")]
    public void Every_command_about_specifications_in_the_other_files_exists_with_its_options(string file)
    {
        var commands = CommandsIn(Read(file)).Where(c => c.IsAboutSpecifications).ToList();

        commands.Should().NotBeEmpty();
        commands.Select(ProblemOf).OfType<string>().Should().BeEmpty();
    }

    [Fact]
    public void The_reference_of_the_guide_has_every_command_about_specifications_with_all_options()
    {
        var guide = Read("docs/user-guide.md");
        var reference = guide[guide.IndexOf("\n### `prybar spec`\n", StringComparison.Ordinal)..];
        reference = reference[..reference.IndexOf("\n### ", 1, StringComparison.Ordinal)];
        var spec = Root.Subcommands.Single(c => c.Name == "spec").Subcommands.Select(c => (Name: $"spec {c.Name}", Command: c));
        var export = Root.Subcommands.Single(c => c.Name == "export").Subcommands.Single(c => c.Name == "spec");
        foreach (var (name, command) in spec.Append(("export spec", export)))
        {
            var line = reference.Split('\n').FirstOrDefault(l => l.StartsWith($"prybar {name} ", StringComparison.Ordinal));
            line.Should().NotBeNull($"the reference has {name}");
            foreach (var option in command.Options)
                line.Should().Contain(option.Name, $"{name} has this option");
        }
    }

    [Theory]
    [InlineData("AGENTS.md")]
    [InlineData("docs/user-guide.md")]
    public void Every_agent_is_listed(string file)
    {
        var text = Read(file);
        var agents = Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Docs", "agents"), "*.md").Select(f => $"`agents/{Path.GetFileName(f)}`").ToList();

        agents.Should().Contain("`agents/spec-writer.md`");
        agents.Where(a => !text.Contains(a, StringComparison.Ordinal)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("prybar spec check --project shop --every", "--every")]
    [InlineData("prybar spec chek --project shop", "chek")]
    [InlineData("prybar spec facts", "--project")]
    [InlineData("prybar spec answer QUE-1 \"it --works\" --project shop", null)]
    [InlineData("prybar spec facts --project <name> [--accept-missing]", null)]
    public void A_wrong_command_is_found(string command, string? problem)
    {
        if (problem is null)
            ProblemOf(new(command, true)).Should().BeNull();
        else
            ProblemOf(new(command, true)).Should().Contain(problem);
    }

    /// <param name="Text">The command.</param>
    /// <param name="IsWhole">Whether it is a line to run. In a sentence, a command can be named without its options.</param>
    private sealed record Line(string Text, bool IsWhole)
    {
        public bool IsAboutSpecifications => Text.StartsWith("prybar spec", StringComparison.Ordinal) || Text.StartsWith("prybar export spec", StringComparison.Ordinal);
    }

    private static List<Line> CommandsIn(string text)
    {
        var blocks = Block().Matches(text).SelectMany(b => b.Groups[1].Value.Split('\n')).Where(l => l.TrimStart().StartsWith("prybar ", StringComparison.Ordinal));
        var inline = Inline().Matches(Block().Replace(text, "\n")).Select(m => m.Groups[1].Value);
        return [.. blocks.Select(l => new Line(Comment().Replace(l, "").Trim(), true)), .. inline.Select(l => new Line(l, false))];
    }

    private static string? ProblemOf(Line line)
    {
        var words = Quoted().Replace(line.Text, "text").Split([' ', '[', ']'], StringSplitOptions.RemoveEmptyEntries)[1..];
        Command command = Root;
        var at = 0;
        for (; at < words.Length && command.Subcommands.Count > 0; at++)
        {
            if (command.Subcommands.FirstOrDefault(c => c.Name == words[at]) is not { } next)
                return $"{line.Text}: there is no command {words[at]}";
            command = next;
        }
        var options = words[at..].Where(w => w.StartsWith("--", StringComparison.Ordinal)).ToList();
        return options.Find(w => !command.Options.Any(o => o.Name == w)) is { } unknown ? $"{line.Text}: there is no option {unknown}"
            : line.IsWhole && command.Options.FirstOrDefault(o => o.Required && !options.Contains(o.Name)) is { } missing ? $"{line.Text}: {missing.Name} is missing" : null;
    }

    [GeneratedRegex("^```[a-z]*\n(.*?)^```", RegexOptions.CultureInvariant | RegexOptions.Singleline | RegexOptions.Multiline)]
    private static partial Regex Block();

    [GeneratedRegex("`(prybar [^`\n]+)`", RegexOptions.CultureInvariant)]
    private static partial Regex Inline();

    [GeneratedRegex(@"\s+#.*$", RegexOptions.CultureInvariant)]
    private static partial Regex Comment();

    [GeneratedRegex("\"[^\"]*\"", RegexOptions.CultureInvariant)]
    private static partial Regex Quoted();
}
