using Laveyana.AI.Client;
using Laveyana.AI.Host;
using Laveyana.AI.Security;

return await RunAsync(args);

static async Task<int> RunAsync(string[] args)
{
    if (args.Length == 0 || args[0] is "--help" or "-h" or "help")
    {
        Console.WriteLine("""
            Laveyana.AI.Host — per-user local AI host
            Commands:
              install [--pipe-name NAME]
              provision --client-id ID [--provider-id ID]
              revoke --client-id ID
              start [--test-fixture] [--attachment-clients ID1,ID2]
              serve [--test-fixture] [--attachment-clients ID1,ID2]
              status
              stop
              uninstall
            Every command accepts --install-dir PATH. Provisioning and uninstall need a stopped host.
            Test fixtures are opt-in. The default executable registers no live providers.
            """);
        return 0;
    }

    using var cancellation = new CancellationTokenSource();
    ConsoleCancelEventHandler handler = (_, e) =>
    {
        e.Cancel = true;
        cancellation.Cancel();
    };
    Console.CancelKeyPress += handler;

    try
    {
        var command = args[0];
        var options = ParseOptions(args.AsSpan(1), command);
        var directory = options.TryGetValue("--install-dir", out var path)
            ? path! : AiInstallationManifestStore.DefaultInstallationDirectory;
        var store = new AiInstallationManifestStore(directory);
        var lifecycle = new HostLifecycle(store, HostLaunchTarget.Current());
        var fixture = options.ContainsKey("--test-fixture");
        var attachmentClients = options.GetValueOrDefault("--attachment-clients")?.Split(',');
        if (attachmentClients is not null && (attachmentClients.Length > 128 ||
            attachmentClients.Any(id => !AiClientCredential.IsValidClientId(id)) ||
            attachmentClients.Distinct(StringComparer.Ordinal).Count() != attachmentClients.Length))
            throw new ArgumentException("Invalid attachment client identifiers.");
        switch (command)
        {
            case "install":
                lifecycle.Install(options.GetValueOrDefault("--pipe-name") ?? AiInstallationManifest.DefaultPipeName);
                Console.WriteLine("installed");
                return 0;
            case "provision":
                lifecycle.ProvisionClient(RequireOption(options, "--client-id"), options.GetValueOrDefault("--provider-id"));
                Console.WriteLine("client-provisioned");
                return 0;
            case "revoke":
                lifecycle.RevokeClient(RequireOption(options, "--client-id"));
                Console.WriteLine("client-revoked");
                return 0;
            case "start":
                await lifecycle.StartAsync(fixture, cancellation.Token, attachmentClients);
                Console.WriteLine("running");
                return 0;
            case "serve":
                await lifecycle.ServeAsync(fixture, cancellation.Token, attachmentClients);
                return 0;
            case "status":
                var status = await lifecycle.StatusAsync(cancellation.Token);
                Console.WriteLine(status);
                return status is "unknown" or "unavailable" ? 1 : 0;
            case "stop":
                await lifecycle.StopAsync(cancellation.Token);
                Console.WriteLine("stopped");
                return 0;
            case "uninstall":
                lifecycle.Uninstall();
                Console.WriteLine("uninstalled");
                return 0;
            default:
                throw new ArgumentException("Unknown command.");
        }
    }
    catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
    {
        return 130;
    }
    catch (Exception exception)
    {
        // Do not show raw configuration/credential parser or provider exception messages.
        Console.Error.WriteLine($"Host operation failed ({exception.GetType().Name}).");
        return 1;
    }
    finally
    {
        Console.CancelKeyPress -= handler;
    }
}

static Dictionary<string, string?> ParseOptions(ReadOnlySpan<string> arguments, string command)
{
    var options = new Dictionary<string, string?>(StringComparer.Ordinal);
    for (var index = 0; index < arguments.Length; index++)
    {
        var name = arguments[index];
        var allowed = name switch
        {
            "--install-dir" => true,
            "--pipe-name" => command == "install",
            "--client-id" => command is "provision" or "revoke",
            "--provider-id" => command == "provision",
            "--test-fixture" or "--attachment-clients" => command is "start" or "serve",
            _ => false
        };
        if (!allowed)
        {
            throw new ArgumentException("Unknown or invalid command option.");
        }

        string? value = null;
        if (name != "--test-fixture")
        {
            if (++index >= arguments.Length || string.IsNullOrWhiteSpace(arguments[index]))
            {
                throw new ArgumentException("Command option requires a value.");
            }
            value = arguments[index];
        }
        if (!options.TryAdd(name, value))
        {
            throw new ArgumentException("Duplicate command option.");
        }
    }
    return options;
}

static string RequireOption(Dictionary<string, string?> options, string name) =>
    options.GetValueOrDefault(name) ?? throw new ArgumentException("Required command option missing.");
