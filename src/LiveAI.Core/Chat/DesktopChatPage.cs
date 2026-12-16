namespace LiveAI.Core.Chat;

public readonly record struct DesktopTextStyle(bool Inline = false, bool Bold = false, bool Italic = false,
    bool Code = false, int? CodeColor = null);

/// <summary>Controls in accessibility tree order. Id identifies a live control, never a screen coordinate.</summary>
public sealed record DesktopControl(string Id, string Role, string Name, bool Enabled = true, bool Current = false,
    bool Collapsed = false, DesktopTextStyle Style = default);

public interface IDesktopChatWindow
{
    IReadOnlyList<DesktopControl> Read();
    // Optional fast path for an idle connection. False requests a full snapshot.
    bool IsCurrent(string document, string editor) => false;
    string Draft(string editorId);
    Task SetDraftAsync(string editorId, string text, CancellationToken token);
    void Invoke(string buttonId);
    void Show();
}

public interface IDesktopDictationWindow
{
    void ClearTranscript(string editorId, string transcript);
}

public interface IDesktopImageUpload
{
    Task AttachAsync(string editorId, IReadOnlyList<string> files, CancellationToken token);
}

internal sealed class DesktopChatPage
{
    public required string Editor { get; init; }
    public required string Title { get; init; }
    public string DocumentTitle { get; init; } = "";
    public string? DraftProject { get; init; }
    public string ConversationTitle => DraftProject == null ? Title : "";
    public ChatProject? Project
    {
        get
        {
            if (DraftProject == null) return Chats.FirstOrDefault(c => c.IsCurrent && c.Title == Title)?.Scope;
            // The composer can run Codex inside a ChatGPT project. Prefer the
            // explicit sidebar scope, using the composer only to disambiguate.
            var matches = Chats.Where(c => c.StartsChat && c.Project == DraftProject).ToList();
            return matches.Count == 1 ? matches[0].Scope : matches.FirstOrDefault(c => c.Scope?.Source == Mode)?.Scope;
        }
    }
    public required string Mode { get; init; }
    public string? Dictate { get; init; }
    public DesktopControl? ModelButton { get; init; }
    public string ModelLabel { get; init; } = "";
    public string? NewChat { get; init; }
    public string? Send { get; init; }
    public string? Stop { get; init; }
    public bool NeedsInput { get; init; }
    public required string[] Attachments { get; init; }
    public bool HasAttachments => Attachments.Length > 0;
    public bool Uploading { get; init; }

    public bool HasExactly(IReadOnlyList<string> files) =>
        Attachments.Length == files.Count && files.All(path =>
            Attachments.Any(name => name.EndsWith(Path.GetFileName(path), StringComparison.Ordinal)));
    public List<DesktopControl> CollapsedSections { get; } = [];
    public Dictionary<string, string> CollapsedProjects { get; } = [];
    public List<RecentChat> Chats { get; } = [];
    public List<ChatMessage> Messages { get; } = [];
    public string? LastUserId { get; private set; }
    public bool ReplyComplete { get; private set; }
    public string Label => Title.Length == 0 ? Mode : $"{Mode} · {Title}";

    public static DesktopChatPage? Parse(IReadOnlyList<DesktopControl> tree)
    {
        var nodes = tree.ToList();
        int main = nodes.FindIndex(n => n.Role == "main");
        if (main < 0) return null;
        int firstEditor = nodes.FindIndex(main, n => n.Role == "composer");
        if (firstEditor < 0) return null;
        // A clarification or approval may have its own input and Send button.
        // Keep navigation available but never automate an answer to that input.
        int editor = nodes.FindLastIndex(n => n.Role == "composer");

        var sidebar = nodes.TakeWhile(n => n.Role != "banner" && n.Role != "main").ToList();
        var actions = nodes.Skip(editor + 1).Where(n => n.Role == "button" && n.Enabled).ToList();
        var body = nodes.GetRange(main, firstEditor - main);
        var title = nodes.FirstOrDefault(n => n.Role == "document")?.Name ?? "";
        // The utility bar moves below the editor as soon as text is entered.
        var project = nodes.Skip(main).LastOrDefault(n => n.Role == "button" &&
            (n.Name.StartsWith("Change project: ") || n.Name.StartsWith("更改项目")))?.Name;
        var draftProject = project?.Split([':', '：'], 2).Last().Trim();
        var codex = actions.Any(n => n.Name is "Change permissions" or "更改权限")
            || nodes[editor].Name is "Work with Codex" or "与 Codex 协作";
        var model = actions.FirstOrDefault(n => n.Name is "Select ChatGPT model" or "选择 ChatGPT 模型"
            || n.Name.StartsWith("GPT-", StringComparison.OrdinalIgnoreCase));
        var modelName = model == null ? "" : nodes.Skip(nodes.IndexOf(model) + 1)
            .TakeWhile(n => n.Role != "button").FirstOrDefault(n => n.Role == "description")?.Name
            ?? model.Name.Split('\u00a0')[0].Trim();
        var page = new DesktopChatPage
        {
            Editor = nodes[editor].Id,
            DocumentTitle = title,
            Dictate = actions.FirstOrDefault(n => n.Name is "Dictate" or "听写" or "语音输入")?.Id,
            ModelButton = model,
            ModelLabel = modelName,
            NeedsInput = editor != firstEditor,
            Mode = codex ? "Codex" : "ChatGPT",
            DraftProject = draftProject,
            Title = draftProject ?? (title is "ChatGPT" or "Codex" ? "" : title),
            NewChat = sidebar.FirstOrDefault(n => n.Role == "button" && n.Name is "New chat" or "新聊天" or "新建聊天")?.Id,
            Send = actions.FirstOrDefault(n => n.Name is "Send" or "Send message" or "Send prompt" or "发送" or "发送消息")?.Id,
            Stop = actions.FirstOrDefault(n => n.Name is "Stop" or "Stop generating" or "Stop response" or "停止" or "停止生成" or "停止回复")?.Id,
            Attachments = nodes.Skip(main).Where(n => n.Role == "button" &&
                (n.Name.StartsWith("Remove ") || n.Name.StartsWith("移除") || n.Name.StartsWith("删除附件")))
                .Select(n => n.Name).ToArray(),
            Uploading = nodes.Skip(main).Any(n => n.Role == "progressbar")
        };
        page.ReadSidebar(sidebar);
        page.ReadMessages(body);
        return page;
    }

    private static readonly string[] ProjectActions = ["New chat in ", "New local chat in ", "Start new chat in "];

    private void ReadSidebar(List<DesktopControl> nodes)
    {
        string section = "";
        ChatProject? scope = null;
        // Project rows have their own New chat button. Nested thread rows have
        // Pin/Archive actions. Never invoke a row's menu or destructive controls.
        for (int i = 0; i < nodes.Count; i++)
        {
            var n = nodes[i];
            if (n.Role == "list")
            {
                section = n.Name.StartsWith("Chats in ") ? n.Name[9..] : n.Name;
                scope = Chats.LastOrDefault(c => c.StartsChat && c.Project == section)?.Scope;
                // A pinned ChatGPT project can expose its chat list before its
                // project action has mounted. Still allow browsing its conversations.
                if (scope == null && n.Name.StartsWith("Chats in ") && section.Length > 0)
                    scope = new ChatProject(n.Id, section, "ChatGPT");
                continue;
            }
            if (n.Role != "button" || !n.Enabled) continue;
            if (n.Collapsed && n.Name is "Pinned" or "Projects" or "已置顶" or "项目" &&
                nodes.Take(i).LastOrDefault(x => x.Role == "heading")?.Name == n.Name)
                CollapsedSections.Add(n);
            var prefix = ProjectActions.FirstOrDefault(p => n.Name.StartsWith(p, StringComparison.Ordinal));
            if (prefix != null || (n.Name.StartsWith("在") && n.Name.EndsWith("新聊天")))
            {
                var project = prefix == null ? n.Name[1..^3].Trim().Trim('“', '”', '「', '」') : n.Name[prefix.Length..];
                var source = prefix == "New chat in " ? "ChatGPT" : "Codex";
                var target = new ChatProject(n.Id, project, source);
                var row = nodes.Take(i).LastOrDefault(x => x.Role == "button" && x.Name == project);
                if (row?.Collapsed == true) CollapsedProjects[n.Id] = row.Id;
                Chats.Add(new RecentChat(n.Name, n.Id, [], false, project, StartsChat: true, Scope: target));
                continue;
            }
            int next = i + 1;
            while (next < nodes.Count && nodes[next].Role is "status" or "description") next++;
            if (next >= nodes.Count || nodes[next].Role != "button" ||
                nodes[next].Name is not ("Pin chat" or "Unpin chat" or "置顶聊天" or "取消置顶聊天")) continue;
            Chats.Add(new RecentChat(n.Name, n.Id, [], n.Current, section, Scope: scope));
        }
    }

    private void ReadMessages(List<DesktopControl> body)
    {
        string? role = null;
        var content = new List<DesktopControl>();
        void Finish()
        {
            if (role != null && content.Count > 0)
            {
                var message = role == "user"
                    ? new ChatMessage("user", string.Concat(content.Select(n => n.Style.Inline ? n.Name : "\n" + n.Name)).Trim())
                    : DesktopReply.FromWindow(content);
                if (message.Text.Length > 0) Messages.Add(message);
            }
            content.Clear();
            role = null;
        }
        foreach (var node in body)
        {
            var name = node.Name.Trim();
            if (node.Role == "heading" && name is "You said:" or "你说：" or "你说:" or "您说：")
            {
                Finish();
                LastUserId = node.Id;
                ReplyComplete = false;
                role = "user";
            }
            else if (node.Role == "heading" && name is "ChatGPT said:" or "Codex said:" or "ChatGPT 说：" or "ChatGPT 说:" or "Codex 说：")
            {
                Finish();
                ReplyComplete = false;
                role = "assistant";
            }
            else if (role == "assistant" && node.Role == "button" && name is "Copy" or "复制")
            {
                Finish();
                ReplyComplete = true;
            }
            else if (role == "user" && node.Role == "button" && name is "Copy message" or "复制消息")
                Finish();
            else if (role == "assistant" && node.Role == "button" && name is "Copy code" or "复制代码")
                content.Add(node with { Role = "code-start" });
            else if (role == "assistant" && node.Role is "listitem" or "row" or "columnheader" or "gridcell" or "cell"
                     or "resource-card" or "changes-card" or "mention")
                content.Add(node);
            else if (role == "assistant" && node.Role == "description" && node.Style.Code)
                content.Add(node);
            else if (role != null && node.Role is "description" or "heading" && name.Length > 0 &&
                     name is not ("Latest response" or "最新回复"))
                content.Add(node);
        }
        Finish();
    }
}
