using System.Text.Json.Serialization;

namespace LiveAI.Core.Configuration;

public sealed record ChatPrompt(string Id, string Name, string Text)
{
    public const string DefaultId = "default";
    public const string NoneId = "none";
    [JsonIgnore] public bool IsNone => Id == NoneId;
    [JsonIgnore] public bool IsReadOnly => IsDefault || IsNone;
    [JsonIgnore] public bool IsDefault => Id == DefaultId;
}

/// <summary>One language's default and custom prompts. None is a UI choice, not a saved prompt.</summary>
public sealed class ChatPrompts
{
    public string SelectedId { get; set; } = ChatPrompt.DefaultId;
    public List<ChatPrompt> Items { get; set; } = [];

    private ChatPrompt _none = None("en");
    [JsonIgnore] public IEnumerable<ChatPrompt> Choices => [Items[0], _none, .. Items.Skip(1)];
    [JsonIgnore] public ChatPrompt Selected => SelectedId == ChatPrompt.NoneId
        ? _none : Items.FirstOrDefault(p => p.Id == SelectedId) ?? Items[0];

    private static ChatPrompt None(string language) => new(ChatPrompt.NoneId, language == "zh" ? "无" : "None", "");

    private static readonly ChatPrompt EnglishDefault = new(ChatPrompt.DefaultId, "Default",
        "Reply in the language I use unless I ask otherwise. Lead with the answer or the most useful next step. " +
        "Keep it brief and conversational, and add detail when it helps. " +
        "If I share a screenshot, use the visible labels and locations to guide me. Say when something is hard to read. " +
        "I may dictate my messages. Use our conversation and any screenshots to make sense of misheard words. " +
        "If the ambiguity would change your answer, ask one short question. " +
        "Charts, images, tables, and code blocks won’t be read aloud. Summarize the key point in plain language first " +
        "so I can follow by listening alone. " +
        "For now, just say “Ready”.");
    private static readonly ChatPrompt ChineseDefault = new(ChatPrompt.DefaultId, "默认",
        "除非我另有要求，请用我提问的语言回答。先说重点，或直接告诉我下一步怎么做。用自然、简洁的口语表达，需要时再展开。" +
        "如果我发了截图，请结合画面上的文字和位置说明。看不清的地方请直说。" +
        "我可能会用语音输入。请结合上下文和截图判断哪些词可能被听错了。如果不同理解会影响答案，请简短地问一句。" +
        "图表、图片、表格和代码块不会被朗读。如果用到这些内容，请先用通俗的话概括要点，让我只听语音也能明白。" +
        "现在只需回复“准备好了”。");

    public static ChatPrompts Create(string language) => new()
    {
        Items = [language == "zh" ? ChineseDefault : EnglishDefault],
        _none = None(language)
    };

    // Earlier releases let users edit these samples in place. Keep any renamed or edited copy.
    private static readonly ChatPrompt[] LegacySamples =
    [
        new("hints", "无剧透提示", "请做我的游戏向导。根据截图和问题，每次只给一条提示，不要透露剧情或直接给出谜底，除非我明确要求。现在只需回复“准备好了”。"),
        new("translate", "屏幕翻译", "请把游戏截图中的对话、菜单和任务目标翻译成简体中文。优先翻译我问到的部分，看不清的地方请说明。现在只需回复“准备好了”。"),
        new("hints", "Spoiler-free hints", "Be my game guide. Give one hint at a time based on my screenshots and questions. Avoid plot spoilers and puzzle solutions unless I ask for them. For now, just say “Ready”."),
        new("translate", "Screen translator", "Translate game dialogue, menus and objectives in my screenshots into English. Focus on the part I ask about and flag anything you cannot read. For now, just say “Ready”.")
    ];

    internal void Normalize(string language)
    {
        var original = language == "zh" ? ChineseDefault : EnglishDefault;
        Items ??= [];
        _none = None(language);
        Items.RemoveAll(p => p is null || p.IsReadOnly || LegacySamples.Contains(p));
        Items.Insert(0, original);
        var ids = new HashSet<string>();
        for (var i = 1; i < Items.Count; i++)
        {
            var item = Items[i];
            if (string.IsNullOrWhiteSpace(item.Id) || string.IsNullOrWhiteSpace(item.Name)
                || string.IsNullOrWhiteSpace(item.Text) || !ids.Add(item.Id))
                Items.RemoveAt(i--);
        }
        SelectedId = Selected.Id;
    }

    public void Add(string name, string text)
    {
        var prompt = new ChatPrompt(Guid.NewGuid().ToString("N"), name, text);
        Items.Add(prompt);
        SelectedId = prompt.Id;
    }

    public void EditSelected(string name, string text)
    {
        var selected = Selected;
        if (selected.IsReadOnly || string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(text)) return;
        Items[Items.IndexOf(selected)] = selected with { Name = name, Text = text };
    }

    public void DeleteSelected()
    {
        if (Selected.IsReadOnly) return;
        Items.Remove(Selected);
        SelectedId = ChatPrompt.DefaultId;
    }
}
