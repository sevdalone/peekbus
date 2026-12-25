namespace Peekbus.Features.Bus;

public sealed record Setting(string Name, string Value);

public sealed record Described(string What, string Icon, string Name, IReadOnlyList<Setting> Settings)
{
    public const string Unset = "Not set";

    public string Parent { get; init; } = "";
    public string Detail { get; init; } = "";
}

public sealed record OneDescribed(IReadOnlyList<Setting> Settings, string RulesTitle = "", string NoRules = "")
{
    public IReadOnlyList<Setting> Rules { get; init; } = [];
}
