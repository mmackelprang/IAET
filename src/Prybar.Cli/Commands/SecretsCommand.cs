// CA1303: CLI output strings are intentionally not localized.
#pragma warning disable CA1303

using System.CommandLine;
using Prybar.Core.Abstractions;
using Prybar.Core.Utilities;
using Prybar.Secrets;
using Microsoft.Extensions.DependencyInjection;

namespace Prybar.Cli.Commands;

internal static class SecretsCommand
{
    private static readonly string TooShort = $"Values with fewer than {KnownSecrets.MinLength} characters, and the address of a server alone, are not removed from exports, because they also occur in ordinary text.";

    private const string Common = "This value is short or a plain word. Exports remove it only where it is a whole word, not from names or types, and not in Base64. A longer value is safer.";

    /// <summary>Says for each name whether exports remove its value, and nothing about the value itself.</summary>
    internal static IEnumerable<string> AuditLines(IReadOnlyDictionary<string, string> secrets) =>
        secrets.Select(s => $"{s.Key,-30} {(!KnownSecrets.IsLongEnough(s.Value) ? "too short to be removed from exports" : KnownSecrets.IsCommon(s.Value) ? "removed from exports as a whole word" : "removed from exports")}");

    internal static Command Create(IServiceProvider services)
    {
        var cmd = new Command("secrets", "Manage project secrets");
        cmd.Add(CreateSetCmd(services));
        cmd.Add(CreateGetCmd(services));
        cmd.Add(CreateListCmd(services));
        cmd.Add(CreateAuditCmd(services));
        return cmd;
    }

    private static Command CreateSetCmd(IServiceProvider services)
    {
        var setCmd = new Command("set", "Set a secret value");
        var projectOption = new Option<string>("--project") { Description = "Project name", Required = true };
        var keyOption = new Option<string>("--key") { Description = "Secret key", Required = true };
        var valueOption = new Option<string>("--value") { Description = "Secret value", Required = true };
        setCmd.Add(projectOption);
        setCmd.Add(keyOption);
        setCmd.Add(valueOption);

        setCmd.SetAction(async (parseResult) =>
        {
            var project = parseResult.GetRequiredValue(projectOption);
            var key = parseResult.GetRequiredValue(keyOption);
            var value = parseResult.GetRequiredValue(valueOption);

            if (!DotEnvSecretsStore.IsValidKey(key))
                throw new CliException("Invalid --key. It cannot be empty, begin with '#', have spaces around it, or contain '=' or a line break.");

            using var scope = services.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<ISecretsStore>();
            GitGuard.EnsureGitignore(Directory.GetCurrentDirectory());
            await store.SetAsync(project, key, value).ConfigureAwait(false);
            Console.WriteLine($"Secret '{key}' set for project '{project}'.");
            if (!KnownSecrets.IsLongEnough(value))
                Console.WriteLine(TooShort);
            else if (KnownSecrets.IsCommon(value))
                Console.WriteLine(Common);
        });
        return setCmd;
    }

    private static Command CreateGetCmd(IServiceProvider services)
    {
        var getCmd = new Command("get", "Get a secret value");
        var projectOption = new Option<string>("--project") { Description = "Project name", Required = true };
        var keyOption = new Option<string>("--key") { Description = "Secret key", Required = true };
        getCmd.Add(projectOption);
        getCmd.Add(keyOption);

        getCmd.SetAction(async (parseResult) =>
        {
            var project = parseResult.GetRequiredValue(projectOption);
            var key = parseResult.GetRequiredValue(keyOption);

            using var scope = services.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<ISecretsStore>();
            var value = await store.GetAsync(project, key).ConfigureAwait(false);

            Console.WriteLine(value ?? throw new CliException($"Secret '{key}' not found in project '{project}'."));
        });
        return getCmd;
    }

    private static Command CreateListCmd(IServiceProvider services)
    {
        var listCmd = new Command("list", "List secret keys (values hidden)");
        var projectOption = new Option<string>("--project") { Description = "Project name", Required = true };
        listCmd.Add(projectOption);

        listCmd.SetAction(async (parseResult) =>
        {
            var project = parseResult.GetRequiredValue(projectOption);

            using var scope = services.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<ISecretsStore>();
            var secrets = await store.ListAsync(project).ConfigureAwait(false);

            if (secrets.Count == 0)
            {
                Console.WriteLine($"No secrets found for project '{project}'.");
                return;
            }

            foreach (var key in secrets.Keys)
                Console.WriteLine(TerminalText.Escape(key));
        });
        return listCmd;
    }

    private static Command CreateAuditCmd(IServiceProvider services)
    {
        var auditCmd = new Command("audit", "Audit secrets usage for a project");
        var projectOption = new Option<string>("--project") { Description = "Project name", Required = true };
        auditCmd.Add(projectOption);

        auditCmd.SetAction(async (parseResult) =>
        {
            var project = parseResult.GetRequiredValue(projectOption);

            using var scope = services.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<ISecretsStore>();
            var secrets = await store.ListAsync(project).ConfigureAwait(false);

            if (secrets.Count == 0)
            {
                Console.WriteLine($"No secrets found for project '{project}'.");
                return;
            }

            Console.WriteLine($"Secrets audit for project: {project}");
            Console.WriteLine($"  Total keys: {secrets.Count}");
            Console.WriteLine();
            foreach (var line in AuditLines(secrets))
                Console.WriteLine($"  {TerminalText.Escape(line)}");
        });

        return auditCmd;
    }
}
