using IntegrationConsole;

namespace IntegrationConsole.Tests;

public sealed class SshBridgeOptionsTests
{
    [Fact]
    public void RequiresFixedHostAndAbsoluteKeyAndHostKeyPaths()
    {
        var values = ValidValues();
        values["BRIDGE_SSH_HOST"] = "-oProxyCommand=unsafe";
        Assert.Throws<ArgumentException>(() => SshBridgeOptions.FromEnvironment(name => values.GetValueOrDefault(name)));

        values = ValidValues();
        values["BRIDGE_SSH_KEY"] = "relative-key";
        Assert.Throws<ArgumentException>(() => SshBridgeOptions.FromEnvironment(name => values.GetValueOrDefault(name)));

        values = ValidValues();
        values.Remove("BRIDGE_SSH_KNOWN_HOSTS");
        Assert.Throws<ArgumentException>(() => SshBridgeOptions.FromEnvironment(name => values.GetValueOrDefault(name)));
    }

    [Fact]
    public void BuildsKeyOnlyStrictHostKeyVerifiedCommandWithFixedRemoteEndpoint()
    {
        var values = ValidValues();
        var options = SshBridgeOptions.FromEnvironment(name => values.GetValueOrDefault(name));
        var arguments = options.CreateArguments();

        Assert.Contains("StrictHostKeyChecking=yes", arguments);
        Assert.Contains("IdentitiesOnly=yes", arguments);
        Assert.Contains("PreferredAuthentications=publickey", arguments);
        Assert.Contains("PasswordAuthentication=no", arguments);
        Assert.Equal("-i", arguments[1]);
        Assert.Equal(values["BRIDGE_SSH_KEY"], arguments[2]);
        Assert.Contains($"UserKnownHostsFile=\"{values["BRIDGE_SSH_KNOWN_HOSTS"]}\"", arguments);
        Assert.Contains("ServerAliveInterval=15", arguments);
        Assert.Contains("ServerAliveCountMax=3", arguments);
        Assert.Contains("ClearAllForwardings=yes", arguments);
        Assert.Equal("vm-bridge", arguments[^2]);
        Assert.Equal(SshBridgeOptions.RemoteCommand, arguments[^1]);
    }

    [Fact]
    public void PreservesWindowsPathsWithSpacesAsSeparateArguments()
    {
        const string key = @"C:\Users\Test User\.ssh\bridge";
        const string knownHosts = @"C:\Users\Test User\.ssh\known_hosts";
        var arguments = new SshBridgeOptions("vm-bridge", key, knownHosts).CreateArguments();

        Assert.Equal("-i", arguments[1]);
        Assert.Equal(key, arguments[2]);
        Assert.Contains($"UserKnownHostsFile=\"{knownHosts}\"", arguments);
    }

    private static Dictionary<string, string?> ValidValues() => new()
    {
        ["BRIDGE_SSH_HOST"] = "vm-bridge",
        ["BRIDGE_SSH_KEY"] = Path.Combine(Path.GetTempPath(), "karena bridge", "bridge"),
        ["BRIDGE_SSH_KNOWN_HOSTS"] = Path.Combine(Path.GetTempPath(), "karena bridge", "known_hosts")
    };
}
