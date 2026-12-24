using Peekbus.Features.Bus;

namespace Peekbus.Features.Rabbit;

internal static class RabbitRoutes
{
    public static bool? Takes(string exchangeType, BusEntity binding, string key) => exchangeType switch
    {
        "fanout" => true,
        "direct" => binding.BindingKey == key,
        "topic" => Matches(binding.BindingKey.Split('.'), key.Split('.')),
        _ => null,
    };

    private static bool Matches(string[] pattern, string[] words)
    {
        var reached = new bool[words.Length + 1];
        reached[0] = true;
        foreach (var part in pattern)
        {
            var next = new bool[words.Length + 1];
            for (var i = 0; i <= words.Length; i++)
                next[i] = part == "#" ? reached[i] || i > 0 && next[i - 1] : i > 0 && reached[i - 1] && (part == "*" || part == words[i - 1]);
            reached = next;
        }
        return reached[^1];
    }
}
