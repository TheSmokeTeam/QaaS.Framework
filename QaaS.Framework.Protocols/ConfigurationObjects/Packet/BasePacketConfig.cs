using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using QaaS.Framework.Configurations.CustomValidationAttributes;

namespace QaaS.Framework.Protocols.ConfigurationObjects.Packet;

/// <summary>SSH settings shared by packet replay and capture.</summary>
/// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
public abstract record BasePacketConfig
{
    [Required, Description("SSH server hostname or IP address")]
    public string Host { get; set; } = string.Empty;

    [Range(1, 65535), Description("SSH server port"), DefaultValue(22)]
    public int Port { get; set; } = 22;

    [Required, RegularExpression(@"^SHA256:[A-Za-z0-9+/]{43}$"),
     Description("Expected SSH server host key fingerprint in OpenSSH SHA256 format")]
    public string HostKeySha256 { get; set; } = string.Empty;

    [Required, Description("SSH username")]
    public string Username { get; set; } = string.Empty;

    [RequiredIfAny(nameof(PrivateKeyPath), [null]), DefaultValue(null),
     Description("SSH password, required when PrivateKeyPath is omitted")]
    public string? Password { get; set => field = string.IsNullOrWhiteSpace(value) ? null : value; }

    [Description("Path to the SSH private key on the Runner"), DefaultValue(null)]
    public string? PrivateKeyPath { get; set => field = string.IsNullOrWhiteSpace(value) ? null : value; }

    [NullIfAny(nameof(PrivateKeyPath), [null]), Description("SSH private key passphrase"), DefaultValue(null)]
    public string? PrivateKeyPassphrase { get; set => field = string.IsNullOrWhiteSpace(value) ? null : value; }

    [EnumDataType(typeof(PacketOperatingSystem)), DefaultValue(PacketOperatingSystem.Linux),
     Description("Operating system of the machine running the packet tools. Defaults to Linux")]
    public PacketOperatingSystem OperatingSystem { get; set; } = PacketOperatingSystem.Linux;

    // A paired startup waits for both command timeouts in one signed millisecond interval.
    [Range(1, int.MaxValue / 1000 / 2), DefaultValue(30), Description("Timeout in seconds for SSH setup and tool startup")]
    public int CommandTimeoutSeconds { get; set; } = 30;
}
