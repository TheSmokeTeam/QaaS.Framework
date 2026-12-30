using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using QaaS.Framework.Configurations.CustomValidationAttributes;

namespace QaaS.Framework.Protocols.ConfigurationObjects.Packet;

/// <summary>SSH settings shared by packet replay and capture.</summary>
/// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
public abstract record BasePacketConfig
{
    // SSH endpoint
    /// <summary>SSH server hostname or IP address.</summary>
    [Required, Description("Hostname or IP address of the bench's SSH server.")]
    public string Host { get; set; } = string.Empty;

    /// <summary>SSH port on the bench. The default is 22.</summary>
    [
        Range(1, 65535),
        Description("TCP port of the bench's SSH service. Defaults to 22."),
        DefaultValue(22)
    ]
    public int Port { get; set; } = 22;

    // SSH login
    /// <summary>Account authorized to run this action’s packet tool on the bench.</summary>
    [
        Required,
        Description(
            "SSH account on the bench. Use Password or PrivateKeyPath to log in. See HostKeySha256 for server verification."
        )
    ]
    public string Username { get; set; } = string.Empty;

    /// <summary>SSH password. Required when no private key is configured.</summary>
    [
        RequiredIfAny(nameof(PrivateKeyPath), [null]),
        MinLength(1),
        RegularExpression(@"^\s*\S[\s\S]*$"),
        DefaultValue(null),
        Description("SSH account password. Required when PrivateKeyPath is omitted.")
    ]
    public string? Password { get; set; }

    /// <summary>Path to the private key on the Runner host.</summary>
    [
        Description(
            "Private key file path on the machine running QaaS. For key login, register the matching public key for Username on the bench."
        ),
        MinLength(1),
        RegularExpression(@"^\s*\S[\s\S]*$"),
        DefaultValue(null)
    ]
    public string? PrivateKeyPath { get; set; }

    /// <summary>Passphrase for the configured private key, if encrypted.</summary>
    [
        NullIfAny(nameof(PrivateKeyPath), [null]),
        Description("Passphrase for PrivateKeyPath. Required only for an encrypted key."),
        DefaultValue(null)
    ]
    public string? PrivateKeyPassphrase { get; set; }

    // SSH server verification
    /// <summary>Optional fingerprint used to verify the SSH server. When omitted, Runner uses the account's known_hosts file.</summary>
    [
        DefaultValue(null),
        MinLength(50),
        RegularExpression(@"\ASHA256:[A-Za-z0-9+/]{43}\z"),
        Description(
            "Trusted fingerprint of the SSH server's host key in OpenSSH format, including the SHA256: prefix. If omitted, QaaS uses ssh-keygen to look up Host and Port in the runner account's ~/.ssh/known_hosts file. This applies to both password and private-key login."
        )
    ]
    public string? HostKeySha256 { get; set; }

    // Remote execution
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
