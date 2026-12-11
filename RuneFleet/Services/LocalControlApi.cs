using System.Text.Json;
using System.Text.Json.Serialization;
using RuneFleet.Models;

namespace RuneFleet.Services
{
    internal sealed record ControlRequest(string Cmd, string? Name = null, string? Group = null);

    internal sealed record ControlResponse(bool Ok, object? Data = null, string? Error = null)
    {
        public static ControlResponse Fail(string error) => new(false, Error: error);
        public static ControlResponse Accepted { get; } = new(true, new { Status = "accepted" });
    }

    internal sealed record RunningAccount(string Name, int Pid);

    internal sealed class LocalControlApi(
        IReadOnlyList<Account> accounts,
        Func<Account, RunningAccount?> getRunningAccount,
        Func<Account, bool> isLaunchPending,
        Func<Account, ControlResponse> launch,
        Func<Account[], ControlResponse> launchGroup,
        CancellationToken launchLifetime)
    {
        internal const string AlreadyRunning = "already running";
        internal const string NothingToLaunch = "nothing to launch";

        // Only these fields cross the pipe. Account and its raw arguments are never serialized.
        private sealed record AccountInfo(string Name, string[] Groups, string Client, bool Running, int? Pid);

        internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        internal static string NameFor(Account account) =>
            string.IsNullOrWhiteSpace(account.DisplayName) ? "(no name)" : account.DisplayName;

        internal static async Task<string> DispatchAsync(string line,
            Func<ControlRequest, CancellationToken, Task<ControlResponse>> handle, CancellationToken token)
        {
            ControlRequest? request;
            try
            {
                request = JsonSerializer.Deserialize<ControlRequest>(line, JsonOptions);
            }
            catch (JsonException)
            {
                return Serialize(ControlResponse.Fail("Invalid JSON request."));
            }

            string? error = request?.Cmd switch
            {
                null or "" => "A command is required.",
                "launch" when string.IsNullOrWhiteSpace(request.Name) => "An account name is required.",
                "launchGroup" when string.IsNullOrWhiteSpace(request.Group) => "A group name is required.",
                "ping" or "listAccounts" or "listRunning" or "launch" or "launchGroup" => null,
                _ => "Unknown command."
            };
            if (error != null)
                return Serialize(ControlResponse.Fail(error));

            try
            {
                return Serialize(await handle(request!, token).ConfigureAwait(false));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // Exception messages can contain account data or saved client arguments.
                return Serialize(ControlResponse.Fail("RuneFleet could not complete the command."));
            }
        }

        internal static string Serialize(ControlResponse response) => JsonSerializer.Serialize(response, JsonOptions);

        internal ControlResponse Handle(ControlRequest request) => request.Cmd switch
        {
            "ping" => new(true),
            "listAccounts" => new(true, accounts.Select(ToAccountInfo).ToArray()),
            "listRunning" => new(true, accounts.Select(getRunningAccount).OfType<RunningAccount>().ToArray()),
            "launch" or "launchGroup" when launchLifetime.IsCancellationRequested => ControlResponse.Fail("RuneFleet is closing."),
            "launch" => LaunchNamedAccount(request.Name!),
            "launchGroup" => LaunchNamedGroup(request.Group!),
            _ => ControlResponse.Fail("Unknown command.")
        };

        private AccountInfo ToAccountInfo(Account account)
        {
            var running = getRunningAccount(account);
            var clientName = Path.GetFileName(account.Client);
            var client = string.IsNullOrWhiteSpace(clientName) || clientName.Contains("osclient", StringComparison.OrdinalIgnoreCase)
                ? "Official"
                : clientName.Contains("runelite", StringComparison.OrdinalIgnoreCase) ? "RuneLite" : "Other";
            return new(NameFor(account), account.Group ?? [], client, running != null, running?.Pid);
        }

        internal ControlResponse LaunchAccount(Account account)
        {
            if (launchLifetime.IsCancellationRequested)
                return ControlResponse.Fail("RuneFleet is closing.");
            if (getRunningAccount(account) != null)
                return ControlResponse.Fail(AlreadyRunning);
            if (isLaunchPending(account))
                return ControlResponse.Fail("This account is already being launched.");
            if (!ClientProcessService.IsClientPathValid(ClientProcessService.GetClientPath(account)))
                return ControlResponse.Fail("The configured client executable does not exist.");

            return launch(account);
        }

        internal ControlResponse LaunchGroup(IEnumerable<Account> group)
        {
            if (launchLifetime.IsCancellationRequested)
                return ControlResponse.Fail("RuneFleet is closing.");

            var members = group.Where(account => !isLaunchPending(account) && getRunningAccount(account) == null).ToArray();
            if (members.Length == 0)
                return ControlResponse.Fail(NothingToLaunch);
            if (members.Any(account => !ClientProcessService.IsClientPathValid(ClientProcessService.GetClientPath(account))))
                return ControlResponse.Fail("A configured client executable in this group does not exist.");

            return launchGroup(members);
        }

        private ControlResponse LaunchNamedAccount(string name)
        {
            var matches = FindMatches(accounts, NameFor, name);
            return matches.Length switch
            {
                0 => ControlResponse.Fail("Account not found."),
                1 => LaunchAccount(matches[0]),
                _ => ControlResponse.Fail("ambiguous group/account name")
            };
        }

        private ControlResponse LaunchNamedGroup(string name)
        {
            var names = accounts.SelectMany(account => account.Group ?? []).Distinct(StringComparer.Ordinal);
            var matches = FindMatches(names, group => group, name);
            return matches.Length switch
            {
                0 => ControlResponse.Fail("Group not found."),
                1 => LaunchGroup(accounts.Where(account => account.Group?.Contains(matches[0]) == true)),
                _ => ControlResponse.Fail("ambiguous group/account name")
            };
        }

        private static T[] FindMatches<T>(IEnumerable<T> choices, Func<T, string> getName, string name)
        {
            var exact = choices.Where(choice => string.Equals(getName(choice), name, StringComparison.Ordinal)).Take(2).ToArray();
            return exact.Length > 0 ? exact : choices
                .Where(choice => string.Equals(getName(choice), name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        }
    }
}
