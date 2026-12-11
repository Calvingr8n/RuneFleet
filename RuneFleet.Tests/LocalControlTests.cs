using System.ComponentModel;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using RuneFleet.Models;
using RuneFleet.Services;

namespace RuneFleet.Tests;

public class LocalControlTests
{
    [Theory]
    [InlineData("{", "Invalid JSON request.")]
    [InlineData("[]", "Invalid JSON request.")]
    [InlineData("null", "A command is required.")]
    [InlineData("{}", "A command is required.")]
    [InlineData("""{"cmd":"focus"}""", "Unknown command.")]
    [InlineData("""{"cmd":"launch","name":42}""", "Invalid JSON request.")]
    [InlineData("""{"cmd":"launch","name":" "}""", "An account name is required.")]
    [InlineData("""{"cmd":"launchGroup"}""", "A group name is required.")]
    public async Task InvalidRequestsDoNotReachTheLauncher(string request, string error)
    {
        var json = await LocalControlApi.DispatchAsync(request,
            (_, _) => throw new Xunit.Sdk.XunitException("Unexpected dispatch"), CancellationToken.None);
        Assert.Equal(JsonSerializer.Serialize(new { ok = false, error }), json);
    }

    [Fact]
    public async Task LaunchAndGroupDispatchOnlyConfiguredTargets()
    {
        var account = new Account { DisplayName = "Example Name", Group = ["Example Group"], Client = Environment.ProcessPath };
        var secondMember = new Account { DisplayName = "Second Member", Group = ["Example Group"], Client = Environment.ProcessPath };
        Account? launched = null;
        Account[]? group = null;
        var accounts = new List<Account> { account, new() { Group = ["Example Group Extra"] }, secondMember, new() };
        var api = new LocalControlApi(accounts, _ => null, _ => false,
            target => { launched = target; return ControlResponse.Accepted; },
            members => { group = members; return ControlResponse.Accepted; }, CancellationToken.None);

        const string accepted = """{"ok":true,"data":{"status":"accepted"}}""";
        Assert.Equal("""{"ok":true}""", await DispatchAsync(api, """{"cmd":"ping"}"""));
        Assert.Equal(accepted, await DispatchAsync(api, """{"cmd":"launch","name":"example name"}"""));
        Assert.Same(account, launched);
        Assert.Equal(accepted, await DispatchAsync(api, """{"cmd":"launchGroup","group":"example GROUP"}"""));
        Assert.Equal(new[] { account, secondMember }, group);

        launched = null;
        accounts.Add(account.Clone());
        Assert.Contains("Account not found.", await DispatchAsync(api, """{"cmd":"launch","name":"Missing"}"""));
        Assert.Contains("ambiguous group/account name", await DispatchAsync(api, """{"cmd":"launch","name":"Example Name"}"""));
        Assert.Null(launched);
    }

    [Fact]
    public void ExactNamesWinAndAmbiguousCaseFallbacksFail()
    {
        var first = new Account { DisplayName = "Crafter", Group = ["Skills"], Client = Environment.ProcessPath };
        var second = new Account { DisplayName = "CRAFTER", Group = ["SKILLS"], Client = Environment.ProcessPath };
        var api = new LocalControlApi([first, second], _ => null, _ => false, target => new(true, target),
            members => new(true, Assert.Single(members)), CancellationToken.None);

        Assert.Same(first, api.Handle(new("launch", Name: "Crafter")).Data);
        Assert.Same(second, api.Handle(new("launch", Name: "CRAFTER")).Data);
        Assert.Same(first, api.Handle(new("launchGroup", Group: "Skills")).Data);
        Assert.Same(second, api.Handle(new("launchGroup", Group: "SKILLS")).Data);
        Assert.Equal(ControlResponse.Fail("ambiguous group/account name"), api.Handle(new("launch", Name: "crafter")));
        Assert.Equal(ControlResponse.Fail("ambiguous group/account name"), api.Handle(new("launchGroup", Group: "skills")));
    }

    [Fact]
    public async Task AlreadyRunningAccountCannotLaunchAgain()
    {
        var account = new Account { DisplayName = "Example", Group = ["Group"] };
        var api = new LocalControlApi([account], _ => new("Example", 123), _ => false, _ => throw new InvalidOperationException(),
            _ => throw new InvalidOperationException(), CancellationToken.None);

        Assert.Equal("""{"ok":false,"error":"already running"}""",
            await DispatchAsync(api, """{"cmd":"launch","name":"Example"}"""));
        Assert.Equal(ControlResponse.Fail("nothing to launch"), api.Handle(new("launchGroup", Group: "Group")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GroupLaunchSkipsRunningAndPendingMembers(bool hasEligibleMember)
    {
        var running = new Account { Group = ["Group"] };
        var pending = new Account { Group = ["Group"] };
        var eligible = new Account { Group = ["Group"], Client = Environment.ProcessPath };
        Account[] accounts = hasEligibleMember ? [running, pending, eligible] : [running, pending];
        Account[]? launched = null;
        var api = new LocalControlApi(accounts,
            account => account == running ? new("Running", 123) : null,
            account => account == pending,
            _ => throw new InvalidOperationException(),
            members => { launched = members; return ControlResponse.Accepted; }, CancellationToken.None);

        var response = api.Handle(new("launchGroup", Group: "Group"));

        if (hasEligibleMember)
        {
            Assert.Equal(ControlResponse.Accepted, response);
            Assert.Equal(new[] { eligible }, launched);
        }
        else
        {
            Assert.Equal(ControlResponse.Fail("nothing to launch"), response);
            Assert.Null(launched);
        }
    }

    [Fact]
    public void ClosingRejectsAccountAndGroupLaunches()
    {
        using var lifetime = new CancellationTokenSource();
        var account = new Account { DisplayName = "Example", Group = ["Group"], Client = Environment.ProcessPath };
        var api = new LocalControlApi([account], _ => null, _ => false, _ => ControlResponse.Accepted, _ => ControlResponse.Accepted,
            lifetime.Token);

        Assert.True(api.Handle(new("launch", Name: "Example")).Ok);
        lifetime.Cancel();

        var closing = ControlResponse.Fail("RuneFleet is closing.");
        Assert.Equal(closing, api.Handle(new("launch", Name: "Example")));
        Assert.Equal(closing, api.Handle(new("launchGroup", Group: "Group")));
        Assert.Equal(closing, api.LaunchAccount(account));
        Assert.Equal(closing, api.LaunchGroup([account]));
    }

    [Fact]
    public void EnvironmentVariablesInClientPathsResolveBeforeLaunchValidation()
    {
        var variable = "RUNEFLEET_TEST_CLIENT_" + Guid.NewGuid().ToString("N");
        var executable = Assert.IsType<string>(Environment.ProcessPath);
        var account = new Account
        {
            DisplayName = "Example",
            Group = ["Group"],
            Client = $"%{variable}%\\{Path.GetFileName(executable)}"
        };
        var api = new LocalControlApi([account], _ => null, _ => false, _ => ControlResponse.Accepted,
            _ => ControlResponse.Accepted, CancellationToken.None);

        try
        {
            Environment.SetEnvironmentVariable(variable, Path.GetDirectoryName(executable));

            Assert.Equal(executable, ClientProcessService.GetClientPath(account));
            Assert.Equal(ControlResponse.Accepted, api.Handle(new("launch", Name: "Example")));
            Assert.Equal(ControlResponse.Accepted, api.Handle(new("launchGroup", Group: "Group")));
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Fact]
    public void BareExecutableOnPathPassesAccountAndGroupLaunchValidation()
    {
        var account = new Account { DisplayName = "Example", Group = ["Group"], Client = "where.exe" };
        var api = new LocalControlApi([account], _ => null, _ => false, _ => ControlResponse.Accepted,
            _ => ControlResponse.Accepted, CancellationToken.None);

        Assert.False(File.Exists(account.Client));
        Assert.Equal(ControlResponse.Accepted, api.Handle(new("launch", Name: "Example")));
        Assert.Equal(ControlResponse.Accepted, api.Handle(new("launchGroup", Group: "Group")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MissingExecutablePathRejectsAccountAndGroupLaunches(bool rooted)
    {
        var path = Path.Combine(Guid.NewGuid().ToString("N"), "client.exe");
        var account = new Account
        {
            DisplayName = "Example",
            Group = ["Group"],
            Client = rooted ? Path.Combine(Path.GetTempPath(), path) : path
        };
        var api = new LocalControlApi([account], _ => null, _ => false, _ => ControlResponse.Accepted, _ => ControlResponse.Accepted,
            CancellationToken.None);

        Assert.Equal(ControlResponse.Fail("The configured client executable does not exist."),
            api.Handle(new("launch", Name: "Example")));
        Assert.Equal(ControlResponse.Fail("A configured client executable in this group does not exist."),
            api.Handle(new("launchGroup", Group: "Group")));
    }

    [Fact]
    public async Task ListAccountsIncludesOnlyApprovedFieldsFromExampleCsv()
    {
        var manager = new AccountManager();
        Assert.True(manager.Load(Path.Combine(AppContext.BaseDirectory, "example_accounts.csv")));
        var named = manager.Accounts[1];
        var unnamed = manager.Accounts[2];
        named.AccessToken = "fake-access-value";
        named.RefreshToken = "fake-refresh-value";
        named.Extra = ["fake-unrecognized-column-value"];
        named.Arguments += " --another-argument=fake-private-argument";
        unnamed.DisplayName = null;
        var api = new LocalControlApi(manager.Accounts,
            account => account == named ? new(LocalControlApi.NameFor(account), 123) : null, _ => false,
            _ => throw new InvalidOperationException(), _ => throw new InvalidOperationException(), CancellationToken.None);

        var json = await DispatchAsync(api, """{"cmd":"listAccounts"}""");
        using var response = JsonDocument.Parse(json);
        Assert.True(response.RootElement.GetProperty("ok").GetBoolean());
        var list = response.RootElement.GetProperty("data");
        Assert.Equal(3, list.GetArrayLength());
        Assert.Equal("(no name)", list[2].GetProperty("name").GetString());
        Assert.Equal("Official", list[2].GetProperty("client").GetString());
        Assert.Equal("RuneLite", list[1].GetProperty("client").GetString());
        Assert.Equal("Crafter", list[1].GetProperty("groups")[1].GetString());
        Assert.True(list[1].GetProperty("running").GetBoolean());
        Assert.Equal(123, list[1].GetProperty("pid").GetInt32());
        Assert.False(list[0].GetProperty("running").GetBoolean());
        Assert.Equal(new[] { "client", "groups", "name", "running" }, FieldNames(list[0]));
        Assert.Equal(new[] { "client", "groups", "name", "pid", "running" }, FieldNames(list[1]));
        foreach (var value in new[] { named.AccessToken, named.RefreshToken, named.SessionId, named.CharacterId,
                     unnamed.SessionId, unnamed.CharacterId, named.Extra[0], "fake-private-argument", "AppData" })
            Assert.DoesNotContain(value!, json);

        using var running = JsonDocument.Parse(await DispatchAsync(api, """{"cmd":"listRunning"}"""));
        var client = Assert.Single(running.RootElement.GetProperty("data").EnumerateArray());
        Assert.Equal(new[] { "name", "pid" }, FieldNames(client));
        Assert.Equal(named.DisplayName, client.GetProperty("name").GetString());
        Assert.Equal(123, client.GetProperty("pid").GetInt32());
    }

    [Fact]
    public async Task DispatchErrorsNeverRevealExceptionText()
    {
        var json = await LocalControlApi.DispatchAsync("""{"cmd":"launch","name":"Test"}""",
            (_, _) => throw new InvalidOperationException("fake-secret-from-launcher"), CancellationToken.None);
        Assert.Equal("""{"ok":false,"error":"RuneFleet could not complete the command."}""", json);
    }

    [Theory]
    [InlineData("--profile --another-option=fake-private-argument")]
    [InlineData("--profile=\"unfinished --another-option=fake-private-argument")]
    [InlineData("""--profile="escaped\" --another-option=fake-private-argument "more text"\""what follows""")]
    public async Task AccountListingsNeverReadProfilesFromArguments(string arguments)
    {
        var account = new Account { DisplayName = "Example Name", Arguments = arguments };
        var api = new LocalControlApi([account], _ => null, _ => false,
            _ => throw new InvalidOperationException(), _ => throw new InvalidOperationException(), CancellationToken.None);

        var json = await DispatchAsync(api, """{"cmd":"listAccounts"}""");
        Assert.DoesNotContain("fake-private-argument", json);
        using var response = JsonDocument.Parse(json);
        Assert.False(response.RootElement.GetProperty("data")[0].TryGetProperty("profile", out _));
    }

    [Fact]
    public async Task PipeRoundTripKeepsTheConnectionUsableAndSupportsNewClients()
    {
        var account = new Account { DisplayName = "Example Name", Client = Environment.ProcessPath };
        var launched = new TaskCompletionSource<Account>(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = new LocalControlApi([account], _ => null, _ => false,
            target => { launched.SetResult(target); return ControlResponse.Accepted; },
            _ => ControlResponse.Fail("Group not found."), CancellationToken.None);
        var name = "RuneFleet.Control.Test." + Guid.NewGuid().ToString("N");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        await using var server = new LocalControlPipe(name, (request, _) => Task.FromResult(api.Handle(request)));
        Assert.Throws<Win32Exception>(() => new LocalControlPipe(name, (_, _) => Task.FromResult(new ControlResponse(true))));

        using (var client = new NamedPipeClientStream(".", name, PipeDirection.InOut,
                   PipeOptions.Asynchronous, TokenImpersonationLevel.Identification))
        {
            await client.ConnectAsync(token);
            using var identity = WindowsIdentity.GetCurrent();
            var security = client.GetAccessControl();
            Assert.Equal(identity.User, security.GetOwner(typeof(SecurityIdentifier)));
            var rule = Assert.Single(security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<PipeAccessRule>());
            Assert.Equal(identity.User, rule.IdentityReference);
            Assert.Equal(AccessControlType.Allow, rule.AccessControlType);

            var requests = """
                {"cmd":"ping"}
                {"cmd":"badCommand"}
                {"cmd":"launch","name":"Example Name"}
                """ + "\n";
            await client.WriteAsync(Encoding.UTF8.GetBytes(requests), token);
            using var reader = new StreamReader(client);
            Assert.Equal("""{"ok":true}""", await reader.ReadLineAsync(token));
            Assert.Equal("""{"ok":false,"error":"Unknown command."}""", await reader.ReadLineAsync(token));
            Assert.Equal("""{"ok":true,"data":{"status":"accepted"}}""", await reader.ReadLineAsync(token));
            Assert.Same(account, await launched.Task.WaitAsync(token));
        }

        Assert.Equal("""{"ok":false,"error":"Group not found."}""",
            await SendRequestAsync(name, """{"cmd":"launchGroup","group":"Missing"}""", token));
    }

    [Fact]
    public async Task OversizedRequestClosesConnectionBeforeDispatch()
    {
        var name = NewPipeName();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        int dispatched = 0;
        await using var server = new LocalControlPipe(name, (_, _) =>
        {
            Interlocked.Increment(ref dispatched);
            return Task.FromResult(new ControlResponse(true));
        });
        using var client = CreateClient(name);
        await client.ConnectAsync(token);
        await WriteLineAsync(client, new string('x', 4097), token);
        using var reader = new StreamReader(client);

        Assert.Null(await reader.ReadLineAsync(token));
        Assert.Equal(0, Volatile.Read(ref dispatched));
        Assert.Equal("""{"ok":true}""", await SendRequestAsync(name, """{"cmd":"ping"}""", token));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SlowRequestAndTotalConnectionLifetimeReleaseTheInstance(bool slowRequest)
    {
        var name = NewPipeName();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = timeout.Token;
        var shortLimit = TimeSpan.FromSeconds(1);
        var longLimit = TimeSpan.FromSeconds(10);
        int dispatched = 0;
        await using var server = new LocalControlPipe(name, (_, _) =>
        {
            Interlocked.Increment(ref dispatched);
            return Task.FromResult(new ControlResponse(true));
        }, requestTimeout: slowRequest ? shortLimit : longLimit,
            connectionLifetime: slowRequest ? longLimit : shortLimit);
        using var client = CreateClient(name);
        await client.ConnectAsync(token);
        using var reader = new StreamReader(client);

        if (slowRequest)
            await client.WriteAsync("{\"cmd\":"u8.ToArray(), token);
        else
        {
            await WriteLineAsync(client, """{"cmd":"ping"}""", token);
            Assert.Equal("""{"ok":true}""", await reader.ReadLineAsync(token));
        }

        Assert.Null(await reader.ReadLineAsync(token));
        Assert.Equal(slowRequest ? 0 : 1, Volatile.Read(ref dispatched));
        Assert.Equal("""{"ok":true}""", await SendRequestAsync(name, """{"cmd":"ping"}""", token));
    }

    [Fact]
    public async Task FourConnectionsCanProceedAndTheRequestCountIsBounded()
    {
        var name = NewPipeName();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        await using var server = new LocalControlPipe(name, (_, _) => Task.FromResult(new ControlResponse(true)),
            requestTimeout: TimeSpan.FromSeconds(10));
        using var first = CreateClient(name);
        using var second = CreateClient(name);
        using var third = CreateClient(name);
        using var fourth = CreateClient(name);
        foreach (var client in new[] { first, second, third, fourth })
            await client.ConnectAsync(token);

        using (var probe = new CancellationTokenSource(TimeSpan.FromMilliseconds(250)))
        {
            using var extra = CreateClient(name);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => extra.ConnectAsync(probe.Token));
        }

        using var reader = new StreamReader(fourth);
        for (int i = 0; i < 32; i++)
        {
            await WriteLineAsync(fourth, """{"cmd":"ping"}""", token);
            Assert.Equal("""{"ok":true}""", await reader.ReadLineAsync(token));
        }

        Assert.Null(await reader.ReadLineAsync(token));
        Assert.Equal("""{"ok":true}""", await SendRequestAsync(name, """{"cmd":"ping"}""", token));
    }

    [Fact]
    public async Task EarlyDisconnectsDoNotStopTheListener()
    {
        var name = NewPipeName();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        await using var server = new LocalControlPipe(name, (_, _) => Task.FromResult(new ControlResponse(true)));
        for (int i = 0; i < 12; i++)
        {
            using var client = CreateClient(name);
            await client.ConnectAsync(token);
            if (i % 2 == 0)
                await WriteLineAsync(client, """{"cmd":"ping"}""", token);
        }

        // Occupy every slot to verify that each worker can accept again.
        using var first = CreateClient(name);
        using var second = CreateClient(name);
        using var third = CreateClient(name);
        using var fourth = CreateClient(name);
        foreach (var client in new[] { first, second, third, fourth })
        {
            await client.ConnectAsync(token);
            await WriteLineAsync(client, """{"cmd":"ping"}""", token);
            using var reader = new StreamReader(client, leaveOpen: true);
            Assert.Equal("""{"ok":true}""", await reader.ReadLineAsync(token));
        }
        Assert.False(server.Completion.IsCompleted);
    }

    [Fact]
    public async Task StoppingThePipeClosesAnIdleClient()
    {
        var name = "RuneFleet.Control.Test." + Guid.NewGuid().ToString("N");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var server = new LocalControlPipe(name, (_, _) => Task.FromResult(new ControlResponse(true)));
        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await client.ConnectAsync(timeout.Token);
        }
        finally
        {
            await server.DisposeAsync().AsTask().WaitAsync(timeout.Token);
        }
        Assert.Equal(0, await client.ReadAsync(new byte[1], timeout.Token));
    }

    [Fact]
    public async Task RapidOffOnWaitsForTheOldPipeToStop()
    {
        var name = "RuneFleet.Control.Test." + Guid.NewGuid().ToString("N");
        var settingPath = Path.Combine(AppContext.BaseDirectory, name + ".enabled");
        var handling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var starts = 0;
        var host = new LocalControlHost(settingPath, () =>
        {
            var first = ++starts == 1;
            return new LocalControlPipe(name, async (_, _) =>
            {
                if (first)
                {
                    handling.SetResult();
                    await finish.Task;
                }
                return new ControlResponse(true);
            });
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);

        try
        {
            await host.ToggleAsync();
            await client.ConnectAsync(token);
            await client.WriteAsync("{\"cmd\":\"ping\"}\n"u8.ToArray(), token);
            await handling.Task.WaitAsync(token);

            var disable = host.ToggleAsync();
            var enable = host.ToggleAsync();
            Assert.False(disable.IsCompleted);
            Assert.False(enable.IsCompleted);
            Assert.Equal(1, starts);

            finish.SetResult();
            await Task.WhenAll(disable, enable).WaitAsync(token);
            Assert.Equal(2, starts);
            Assert.True(host.IsEnabled);
            Assert.True(File.Exists(settingPath));
            Assert.Equal("""{"ok":true}""", await SendRequestAsync(name, """{"cmd":"ping"}""", token));
        }
        finally
        {
            finish.TrySetResult();
            await host.CloseAsync();
            File.Delete(settingPath);
        }
    }

    private static Task<string> DispatchAsync(LocalControlApi api, string json) =>
        LocalControlApi.DispatchAsync(json, (request, _) => Task.FromResult(api.Handle(request)), CancellationToken.None);

    private static string[] FieldNames(JsonElement json) => json.EnumerateObject().Select(field => field.Name).Order().ToArray();

    private static string NewPipeName() => "RuneFleet.Control.Test." + Guid.NewGuid().ToString("N");

    private static NamedPipeClientStream CreateClient(string name) =>
        new(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);

    private static async Task<string?> SendRequestAsync(string name, string json, CancellationToken token)
    {
        using var client = CreateClient(name);
        await client.ConnectAsync(token);
        await WriteLineAsync(client, json, token);
        using var reader = new StreamReader(client);
        return await reader.ReadLineAsync(token);
    }

    private static Task WriteLineAsync(Stream stream, string line, CancellationToken token) =>
        stream.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), token).AsTask();
}
