using QaaS.Framework.Protocols.ConfigurationObjects.Packet;
using Renci.SshNet;

namespace QaaS.Framework.Protocols.Protocols.Packet;

/// <summary>Opens one authenticated, host-key verified SSH connection per action.</summary>
internal static class PacketConnection
{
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
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrEmpty(home))
                throw new InvalidOperationException(
                    "Cannot locate the Runner account's SSH user profile."
                );
            PacketKnownHosts.Configure(client, Path.Combine(home, ".ssh", "known_hosts"));
            client.Connect();
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }
}
