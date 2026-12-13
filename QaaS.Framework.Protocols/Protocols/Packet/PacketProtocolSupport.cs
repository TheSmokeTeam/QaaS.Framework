using QaaS.Framework.Protocols.ConfigurationObjects.Packet;
using Renci.SshNet;

namespace QaaS.Framework.Protocols.Protocols.Packet;

internal static class PacketProtocolSupport
{
    public static SshCommand RunCommand(
        SshClient client,
        PacketBenchConfig configuration,
        string commandText,
        TimeSpan? timeout = null)
    {
        var command = client.CreateCommand(commandText);
        command.CommandTimeout = timeout ?? TimeSpan.FromSeconds(configuration.CommandTimeoutSeconds);
        command.Execute();
        return command;
    }

    public static ConnectionInfo CreateConnection(PacketBenchConfig configuration)
    {
        var authenticationMethods = new List<AuthenticationMethod>();

        if (!string.IsNullOrWhiteSpace(configuration.Password))
            authenticationMethods.Add(new PasswordAuthenticationMethod(configuration.Username, configuration.Password));

        if (!string.IsNullOrWhiteSpace(configuration.PrivateKeyPath))
        {
            var keyFile = string.IsNullOrWhiteSpace(configuration.PrivateKeyPassphrase)
                ? new PrivateKeyFile(configuration.PrivateKeyPath)
                : new PrivateKeyFile(configuration.PrivateKeyPath, configuration.PrivateKeyPassphrase);
            authenticationMethods.Add(new PrivateKeyAuthenticationMethod(configuration.Username, keyFile));
        }

        if (authenticationMethods.Count == 0)
            throw new ArgumentException(
                "Configure Password or PrivateKeyPath for the remote bench SSH connection.",
                nameof(configuration));

        return new ConnectionInfo(
            configuration.Host,
            configuration.Port,
            configuration.Username,
            authenticationMethods.ToArray());
    }
}
