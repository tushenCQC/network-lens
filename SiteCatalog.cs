namespace NetworkLens;

internal sealed record Site(string Name, string Host);
internal sealed record SiteGroup(string Name, Site[] Sites);

internal static class SiteCatalog
{
    internal static readonly SiteGroup[] Groups =
    [
        new("AI 服务",
        [
            new("OpenAI", "openai.com"),
            new("Gemini", "gemini.google.com"),
            new("Claude", "claude.ai"),
            new("DeepSeek", "chat.deepseek.com")
        ]),
        new("常用网站",
        [
            new("Google", "www.google.com"),
            new("Gmail", "mail.google.com"),
            new("X", "x.com"),
            new("YouTube", "www.youtube.com")
        ])
    ];

    internal static readonly Site[] All = Groups.SelectMany(group => group.Sites).ToArray();
}
