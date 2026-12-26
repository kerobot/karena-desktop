namespace IntegrationConsole;

public sealed record SshBridgeOptions(string Host, string PrivateKeyPath, string KnownHostsPath)
{
    public const string RemoteCommand = "dotnet /opt/karena-desktop/bridge/BridgeHost.dll";

    public static SshBridgeOptions FromEnvironment(Func<string, string?> getEnvironmentVariable)
    {
        ArgumentNullException.ThrowIfNull(getEnvironmentVariable);
        var host = getEnvironmentVariable("BRIDGE_SSH_HOST");
        var keyPath = getEnvironmentVariable("BRIDGE_SSH_KEY");
        var knownHostsPath = getEnvironmentVariable("BRIDGE_SSH_KNOWN_HOSTS");

        if (string.IsNullOrWhiteSpace(host) || host.Length > 253 ||
            !char.IsAsciiLetterOrDigit(host[0]) ||
            host.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('.' or '-')))
            throw new ArgumentException("BRIDGE_SSH_HOST must be a fixed DNS name or SSH config alias.");
        if (string.IsNullOrWhiteSpace(keyPath) || !Path.IsPathFullyQualified(keyPath))
            throw new ArgumentException("BRIDGE_SSH_KEY must be an absolute private-key path.");
        if (string.IsNullOrWhiteSpace(knownHostsPath) || !Path.IsPathFullyQualified(knownHostsPath))
            throw new ArgumentException("BRIDGE_SSH_KNOWN_HOSTS must be an absolute known_hosts path.");

        return new SshBridgeOptions(host, Path.GetFullPath(keyPath), Path.GetFullPath(knownHostsPath));
    }

    public IReadOnlyList<string> CreateArguments() =>
    [
        "-T",
        "-i", PrivateKeyPath,
        "-o", "BatchMode=yes",
        "-o", "IdentitiesOnly=yes",
        "-o", "PreferredAuthentications=publickey",
        "-o", "PasswordAuthentication=no",
        "-o", "KbdInteractiveAuthentication=no",
        "-o", "StrictHostKeyChecking=yes",
        "-o", $"UserKnownHostsFile=\"{KnownHostsPath}\"",
        "-o", "ConnectTimeout=15",
        "-o", "ServerAliveInterval=15",
        "-o", "ServerAliveCountMax=3",
        "-o", "ClearAllForwardings=yes",
        "-o", "ForwardAgent=no",
        "-o", "ForwardX11=no",
        Host,
        RemoteCommand
    ];
}
