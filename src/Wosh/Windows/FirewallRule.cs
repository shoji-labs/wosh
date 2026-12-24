namespace Wosh.Windows;

/// <summary>
/// A Windows Firewall rule, as the registry stores it:
/// <c>v2.33|Action=Allow|Active=TRUE|Dir=In|Protocol=17|Profile=Private|App=C:\...|Name=...|</c>.
/// A field that is absent does not limit the rule.
/// </summary>
public sealed class FirewallRule
{
    private const string Udp = "17"; // IANA's protocol number

    private readonly ILookup<string, string> fields;

    private FirewallRule(ILookup<string, string> fields) => this.fields = fields;

    public string Name => fields["Name"].FirstOrDefault() ?? string.Empty;

    public bool Allows => Has("Action", "Allow");

    public bool Blocks => Has("Action", "Block");

    public static FirewallRule Parse(string text) =>
        new(text.Split('|')
            .Select(field => field.Split('=', 2))
            .Where(parts => parts.Length == 2)
            .ToLookup(parts => parts[0], parts => parts[1], StringComparer.OrdinalIgnoreCase));

    /// <summary>Whether the rule is on and decides about UDP sent to the program on a private network.</summary>
    public bool Covers(string program) =>
        Has("Active", "TRUE")
        && Has("Dir", "In")
        && HasOrIsOpen("Protocol", Udp)
        && HasOrIsOpen("Profile", "Private")
        && fields["App"].Any(app => string.Equals(Environment.ExpandEnvironmentVariables(app), program, StringComparison.OrdinalIgnoreCase));

    private bool Has(string field, string value) => fields[field].Contains(value, StringComparer.OrdinalIgnoreCase);

    private bool HasOrIsOpen(string field, string value) => !fields.Contains(field) || Has(field, value);
}
