using System.Diagnostics;
using QaaS.Framework.Protocols.ConfigurationObjects.Packet;
using Renci.SshNet;

namespace QaaS.Framework.Protocols.Utils.PacketUtils;

/// <summary>Opens one authenticated, host-key verified SSH connection per action.</summary>
internal static class PacketConnection
{
    /// <summary>Authenticates the action after verifying the server's SSH host key.</summary>
    internal static SshClient Connect(BasePacketConfig config)
    {
        var auth = new List<AuthenticationMethod>();
        if (!string.IsNullOrWhiteSpace(config.Password))
            auth.Add(new PasswordAuthenticationMethod(config.Username, config.Password));
        if (!string.IsNullOrWhiteSpace(config.PrivateKeyPath))
        {
            var key = string.IsNullOrWhiteSpace(config.PrivateKeyPassphrase)
                ? new PrivateKeyFile(config.PrivateKeyPath)
                : new PrivateKeyFile(config.PrivateKeyPath, config.PrivateKeyPassphrase);
            auth.Add(new PrivateKeyAuthenticationMethod(config.Username, key));
        }

        var timeout = TimeSpan.FromSeconds(config.CommandTimeoutSeconds);
        var client = new SshClient(
            new ConnectionInfo(config.Host, config.Port, config.Username, auth.ToArray())
            {
                Timeout = timeout,
            }
        )
        {
            KeepAliveInterval = timeout,
        };
        try
        {
            if (config.HostKeySha256 is { } fingerprint)
            {
                client.HostKeyReceived += (_, args) =>
                    args.CanTrust = string.Equals(
                        "SHA256:" + args.FingerPrintSHA256,
                        fingerprint,
                        StringComparison.Ordinal
                    );
            }
            else
            {
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (string.IsNullOrEmpty(home))
                    throw new InvalidOperationException(
                        "Cannot locate the Runner account's SSH user profile."
                    );
                ConfigureKnownHosts(client, Path.Combine(home, ".ssh", "known_hosts"));
            }
            client.Connect();
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    /// <summary>Restricts negotiation to recognized, non-revoked keys for this host and port.</summary>
    internal static void ConfigureKnownHosts(SshClient client, string path)
    {
        var connection = client.ConnectionInfo;
        var host = connection.Host.ToLowerInvariant();
        var endpoint = connection.Port == 22 ? host : $"[{host}]:{connection.Port}";
        var keys = new List<(string Type, string Key)>();
        var revoked = new HashSet<string>();

        foreach (var line in LookupKnownHosts(endpoint, path, connection.Timeout))
        {
            var fields = line.Split([' ', '\t'], 5, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length >= 4 && fields[0] == "@revoked")
                revoked.Add(fields[3]);
            else if (fields.Length >= 3 && !fields[0].StartsWith('@') && !fields[0].StartsWith('#'))
                keys.Add((fields[1], fields[2]));
        }

        keys.RemoveAll(entry => revoked.Contains(entry.Key));
        // Negotiate a key the Runner knows even when the server offers several algorithms.
        var algorithms = connection.HostKeyAlgorithms;
        foreach (var algorithm in algorithms.Keys.ToArray())
        {
            var type = algorithm is "rsa-sha2-256" or "rsa-sha2-512" ? "ssh-rsa" : algorithm;
            if (!keys.Any(entry => entry.Type == type))
                algorithms.Remove(algorithm);
        }

        if (algorithms.Count == 0)
            throw new InvalidOperationException(
                $"No trusted SSH host key for {endpoint} in {path}."
            );

        client.HostKeyReceived += (_, args) =>
        {
            var presented = Convert.ToBase64String(args.HostKey);
            args.CanTrust = keys.Any(entry => entry.Key == presented);
        };
    }

    /// <summary>Uses OpenSSH to match plain and hashed host entries within the connection timeout.</summary>
    private static string[] LookupKnownHosts(string endpoint, string path, TimeSpan timeout)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException(
                $"Runner SSH known_hosts file not found at {path}.",
                path
            );

        var tool = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh-keygen.exe")
            : "/usr/bin/ssh-keygen";
        var start = new ProcessStartInfo(tool)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
            ArgumentList = { "-q", "-F", endpoint, "-f", path },
        };
        using var lookup = Process.Start(start)!;
        // Drain while the child runs: a full stdout pipe can otherwise prevent process exit.
        var timer = Stopwatch.StartNew();
        var output = new List<string>();
        PacketCommand.Stage(
            () =>
            {
                while (lookup.StandardOutput.ReadLine() is { } line)
                    output.Add(line);
            },
            () =>
            {
                try
                {
                    if (!lookup.HasExited)
                        lookup.Kill();
                }
                catch (InvalidOperationException)
                {
                    // The process exited during shutdown.
                }
            },
            timeout,
            CancellationToken.None
        );
        var remaining = timeout - timer.Elapsed;
        if (remaining <= TimeSpan.Zero || !lookup.WaitForExit(remaining))
        {
            if (!lookup.HasExited)
                lookup.Kill();
            throw new TimeoutException($"SSH host lookup timed out for {endpoint}.");
        }
        if (lookup.ExitCode != 0)
            throw new InvalidOperationException(
                $"No trusted SSH host key found for {endpoint} in {path}."
            );
        return output.ToArray();
    }
}
