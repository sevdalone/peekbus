namespace Peekbus.Features.Ai;

public sealed record CloudService(AiProvider Provider, string Name, string KeyLabel, string About, string KeyPage = "", string Company = "",
    string AddressLabel = "", string AddressExample = "", string ModelLabel = "", string ModelExample = "")
{
    public static readonly IReadOnlyList<CloudService> All =
    [
        new(AiProvider.Claude, "Claude", "Anthropic API key", "", "https://platform.claude.com/settings/keys", "Anthropic"),
        new(AiProvider.OpenAi, "OpenAI", "OpenAI API key", "", "https://platform.openai.com/api-keys", "OpenAI"),
        new(AiProvider.Gemini, "Gemini", "Gemini API key", "On Google’s unpaid tier, Google may use what you send to improve its products. Use a key from a billed project for real messages.", "https://aistudio.google.com/apikey", "Google"),
        new(AiProvider.AzureOpenAi, "Azure OpenAI", "Azure OpenAI API key", "Uses a model deployed in your own Azure resource.", "https://ai.azure.com",
            AddressLabel: "Resource address", AddressExample: "https://my-resource.openai.azure.com", ModelLabel: "Deployment name", ModelExample: "Separate several with commas"),
        new(AiProvider.Other, "Other", "API key, if it needs one", "Any service with an OpenAI-compatible address, such as OpenRouter, Mistral or your company’s gateway.",
            AddressLabel: "Address", AddressExample: "https://openrouter.ai/api/v1", ModelLabel: "Model name", ModelExample: "Separate several with commas"),
    ];

    public bool HasAddress => AddressLabel.Length > 0;
    public bool NeedsKey => Provider != AiProvider.Other;

    public static CloudService Of(AiProvider provider) => All.First(s => s.Provider == provider);

    public static Uri? ReadAddress(AiProvider provider, string typed)
    {
        const string chat = "/chat/completions";
        if (!Uri.TryCreate(typed.Trim(), UriKind.Absolute, out var address) || address.UserInfo.Length > 0 || address.Host.Length == 0) return null;
        if (address.Scheme != Uri.UriSchemeHttps && !(address.Scheme == Uri.UriSchemeHttp && address.IsLoopback)) return null;
        if (provider == AiProvider.AzureOpenAi) return new Uri($"{address.GetLeftPart(UriPartial.Authority)}/openai/v1/");
        var path = address.GetLeftPart(UriPartial.Path).TrimEnd('/');
        return new Uri($"{(path.EndsWith(chat, StringComparison.OrdinalIgnoreCase) ? path[..^chat.Length] : path)}/");
    }
}
