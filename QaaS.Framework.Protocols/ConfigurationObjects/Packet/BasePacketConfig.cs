using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using QaaS.Framework.Configurations.CustomValidationAttributes;

namespace QaaS.Framework.Protocols.ConfigurationObjects.Packet;

/// <summary>SSH settings shared by packet replay and capture.</summary>
/// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
public abstract record BasePacketConfig
{
    /// <summary>SSH server hostname or IP address.</summary>
    [Required, Description("SSH server hostname or IP address")]
    public string Host { get; set; } = string.Empty;

    /// <summary>SSH port on the bench. The default is 22.</summary>
    [
        Range(1, 65535),
        Description("TCP port of the bench's SSH service. Defaults to 22."),
        DefaultValue(22)
    ]
    public int Port { get; set; } = 22;

    /// <summary>Optional fingerprint used to verify the SSH server. When omitted, Runner uses the account's known_hosts file.</summary>
    [
        DefaultValue(null),
        MinLength(50),
        RegularExpression(@"\ASHA256:[A-Za-z0-9+/]{43}\z"),
        Description(
            "Verifies the SSH server's identity for both password and private-key login. Set the verified OpenSSH fingerprint with its SHA256: prefix, or omit this field to use a trusted entry matching Host and Port in the QaaS runner account's ~/.ssh/known_hosts file."
        )
    ]
    public string? HostKeySha256 { get; set; }

    /// <summary>Account authorized to run this action’s packet tool on the bench.</summary>
    [
        Required,
        Description(
            "Username for the SSH account on the bench. To log in, use Password or PrivateKeyPath. To verify the server, use HostKeySha256 or the QaaS runner account's known_hosts file."
        )
    ]
    public string Username { get; set; } = string.Empty;

    /// <summary>SSH password. Required when no private key is configured.</summary>
    [
        RequiredIfAny(nameof(PrivateKeyPath), [null]),
        MinLength(1),
        RegularExpression(@"^\s*\S[\s\S]*$"),
        DefaultValue(null),
        Description(
            "Password for the SSH account in Username. Required when PrivateKeyPath is omitted."
        )
    ]
    public string? Password { get; set; }

    /// <summary>Path to the private key on the Runner host.</summary>
    [
        Description(
            "For SSH key login, set the private key file path on the machine running QaaS. Register the matching public key for Username on the bench."
        ),
        MinLength(1),
        RegularExpression(@"^\s*\S[\s\S]*$"),
        DefaultValue(null)
    ]
    public string? PrivateKeyPath { get; set; }

    /// <summary>Passphrase for the configured private key, if encrypted.</summary>
    [
        NullIfAny(nameof(PrivateKeyPath), [null]),
        Description(
            "Unlocks the private key at PrivateKeyPath. Set only if that key is encrypted."
        ),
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
