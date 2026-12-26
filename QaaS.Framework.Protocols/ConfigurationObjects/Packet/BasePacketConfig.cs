using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using QaaS.Framework.Configurations.CustomValidationAttributes;

namespace QaaS.Framework.Protocols.ConfigurationObjects.Packet;

/// <summary>SSH settings shared by packet replay and capture.</summary>
/// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
public abstract record BasePacketConfig
{
    /// <summary>SSH host or address. The Runner verifies its key against the Runner account’s OpenSSH known_hosts file.</summary>
    [
        Required,
        Description(
            "SSH server hostname or IP address. The Runner uses OpenSSH ssh-keygen to look up its trusted key in ~/.ssh/known_hosts"
        )
    ]
    public string Host { get; set; } = string.Empty;

    /// <summary>SSH port on the bench. The default is 22.</summary>
    [Range(1, 65535), Description("SSH server port"), DefaultValue(22)]
    public int Port { get; set; } = 22;

    /// <summary>Account authorized to run this action’s packet tool on the bench.</summary>
    [Required, Description("SSH username")]
    public string Username { get; set; } = string.Empty;

    /// <summary>SSH password. Required when no private key is configured.</summary>
    [
        RequiredIfAny(nameof(PrivateKeyPath), [null]),
        MinLength(1),
        RegularExpression(@"^\s*\S[\s\S]*$"),
        DefaultValue(null),
        Description("SSH password, required when PrivateKeyPath is omitted")
    ]
    public string? Password { get; set; }

    /// <summary>Path to the private key on the Runner host.</summary>
    [
        Description("Path to the SSH private key on the Runner"),
        MinLength(1),
        RegularExpression(@"^\s*\S[\s\S]*$"),
        DefaultValue(null)
    ]
    public string? PrivateKeyPath { get; set; }

    /// <summary>Passphrase for the configured private key, if encrypted.</summary>
    [
        NullIfAny(nameof(PrivateKeyPath), [null]),
        Description("SSH private key passphrase"),
        DefaultValue(null)
    ]
    public string? PrivateKeyPassphrase { get; set; }

    /// <summary>Bench operating system used to select the remote shell. Defaults to Linux.</summary>
    [
        EnumDataType(typeof(PacketOperatingSystem)),
        DefaultValue(PacketOperatingSystem.Linux),
        Description("Operating system of the machine running the packet tools. Defaults to Linux")
    ]
    public PacketOperatingSystem OperatingSystem { get; set; } = PacketOperatingSystem.Linux;

    // SSH and process wait timeouts must fit in a signed millisecond interval.
    /// <summary>Timeout in seconds for connection, tool startup, staging and shutdown. Independent of the consumer idle timeout.</summary>
    [
        Range(1, int.MaxValue / 1000),
        DefaultValue(30),
        Description("Timeout in seconds for SSH setup and tool startup")
    ]
    public int CommandTimeoutSeconds { get; set; } = 30;
}
