using System.Text.Json.Serialization;

namespace LiveAI.Core.Configuration;

public sealed record ChatPrompt(string Id, string Name, string Text)
{
    public const string DefaultId = "default";
    [JsonIgnore] public bool IsDefault => Id == DefaultId;
}

/// <summary>One language's prompts. Only the default is restored on every load.</summary>
public sealed class ChatPrompts
{
    public string SelectedId { get; set; } = ChatPrompt.DefaultId;
    public List<ChatPrompt> Items { get; set; } = [];

    [JsonIgnore]
    public ChatPrompt Selected => Items.FirstOrDefault(p => p.Id == SelectedId) ?? Items[0];

    private static readonly ChatPrompt EnglishDefault = new(ChatPrompt.DefaultId, "Default",
        "You are my gaming assistant. Use my questions and screenshots to suggest what to do next. " +
        "Give short, clear answers that sound natural when read aloud. Reply in the language I use. " +
        "For now, just say “Ready”.");
    private static readonly ChatPrompt ChineseDefault = new(ChatPrompt.DefaultId, "默认",
        "你是我的游戏助手。请结合我的提问和截图，告诉我下一步该怎么做。用我提问的语言简短、清楚地回答，适合直接朗读。现在只需回复“准备好了”。");

    public static ChatPrompts Create(string language) => new()
    {
        Items = language == "zh" ?
        [
            ChineseDefault,
            new("hints", "无剧透提示", "请做我的游戏向导。根据截图和问题，每次只给一条提示，不要透露剧情或直接给出谜底，除非我明确要求。现在只需回复“准备好了”。"),
            new("translate", "屏幕翻译", "请把游戏截图中的对话、菜单和任务目标翻译成简体中文。优先翻译我问到的部分，看不清的地方请说明。现在只需回复“准备好了”。")
        ] :
        [
            EnglishDefault,
            new("hints", "Spoiler-free hints", "Be my game guide. Give one hint at a time based on my screenshots and questions. Avoid plot spoilers and puzzle solutions unless I ask for them. For now, just say “Ready”."),
            new("translate", "Screen translator", "Translate game dialogue, menus and objectives in my screenshots into English. Focus on the part I ask about and flag anything you cannot read. For now, just say “Ready”.")
        ]
    };

    internal void Normalize(string language)
    {
        var original = language == "zh" ? ChineseDefault : EnglishDefault;
        Items ??= [];
        var ids = new HashSet<string> { ChatPrompt.DefaultId };
        if (Items.Count == 0 || Items[0] is not { IsDefault: true }) Items.Insert(0, original);
        Items[0] = original;
        for (var i = 1; i < Items.Count; i++)
        {
            var item = Items[i];
            if (item is null || string.IsNullOrWhiteSpace(item.Id) || string.IsNullOrWhiteSpace(item.Name)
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
        if (selected.IsDefault || string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(text)) return;
        Items[Items.IndexOf(selected)] = selected with { Name = name, Text = text };
    }

    public void DeleteSelected()
    {
        if (Selected.IsDefault) return;
        Items.Remove(Selected);
        SelectedId = ChatPrompt.DefaultId;
    }
}
