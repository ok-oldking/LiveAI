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

/// <summary>One language's prompts. Built-in entries always come first.</summary>
public sealed class ChatPrompts
{
    public string SelectedId { get; set; } = ChatPrompt.DefaultId;
    public List<ChatPrompt> Items { get; set; } = [];

    [JsonIgnore]
    public ChatPrompt Selected => Items.FirstOrDefault(p => p.Id == SelectedId) ?? Items[0];

    private static ChatPrompt None(string language) => new(ChatPrompt.NoneId, language == "zh" ? "无" : "None", "");

    private static readonly ChatPrompt EnglishDefault = new(ChatPrompt.DefaultId, "Default",
        "You are my gaming assistant. Use my questions and screenshots to suggest what to do next. " +
        "I may dictate my messages. Use the conversation and screenshots to work out likely transcription errors, " +
        "especially misheard game terms or names. If the meaning is still unclear, ask one short question. " +
        "Give short, clear answers that sound natural when read aloud. Reply in the language I use. " +
        "Charts, images, tables, and code blocks won’t be read aloud. If you include any, " +
        "first explain the takeaway, key numbers, and next steps in plain sentences so I can follow by listening alone. " +
        "For now, just say “Ready”.");
    private static readonly ChatPrompt ChineseDefault = new(ChatPrompt.DefaultId, "默认",
        "你是我的游戏助手。请结合我的提问和截图，告诉我下一步该怎么做。" +
        "我的消息可能是语音输入的。请结合上下文和截图理解可能的识别错误，尤其是同音字、游戏术语和人名。如果仍不确定我的意思，请简短地问一句。" +
        "用我提问的语言简短、清楚地回答，适合直接朗读。" +
        "图表、图片、表格和代码块不会被朗读。如果用到这些内容，请先用简短的口语说明结论、关键数字和下一步操作，让我只听语音也能明白。" +
        "现在只需回复“准备好了”。");

    public static ChatPrompts Create(string language) => new()
    {
        Items = language == "zh" ?
        [
            ChineseDefault, None(language),
            new("hints", "无剧透提示", "请做我的游戏向导。根据截图和问题，每次只给一条提示，不要透露剧情或直接给出谜底，除非我明确要求。现在只需回复“准备好了”。"),
            new("translate", "屏幕翻译", "请把游戏截图中的对话、菜单和任务目标翻译成简体中文。优先翻译我问到的部分，看不清的地方请说明。现在只需回复“准备好了”。")
        ] :
        [
            EnglishDefault, None(language),
            new("hints", "Spoiler-free hints", "Be my game guide. Give one hint at a time based on my screenshots and questions. Avoid plot spoilers and puzzle solutions unless I ask for them. For now, just say “Ready”."),
            new("translate", "Screen translator", "Translate game dialogue, menus and objectives in my screenshots into English. Focus on the part I ask about and flag anything you cannot read. For now, just say “Ready”.")
        ]
    };

    internal void Normalize(string language)
    {
        var original = language == "zh" ? ChineseDefault : EnglishDefault;
        Items ??= [];
        Items.RemoveAll(p => p is null || p.IsReadOnly);
        Items.InsertRange(0, [original, None(language)]);
        var ids = new HashSet<string>();
        for (var i = 2; i < Items.Count; i++)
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
