using System.Net.Http;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.Command;
using Dalamud.Interface;
using Dalamud.Interface.Textures;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Roxyz0501.Dalamud.CommonUi;

namespace RoxyzsPortal;

public sealed class Plugin : IDalamudPlugin
{
    private const string Command = "/roxyzsportal";
    private static readonly PluginCommand OpenCommand = new(Command, new InfoText(
        Loc.Get("en", "Help"), Loc.Get("ja", "Help"), Loc.Get("de", "Help"), Loc.Get("fr", "Help"),
        Loc.Get("ko", "Help"), Loc.Get("zh-Hans", "Help"), Loc.Get("zh-Hant", "Help")));
    private readonly StandardPluginCommands commandsTab = new(OpenCommand);
    private static readonly PluginDependency[] Dependencies = [];
    private readonly StandardPluginInfo info = new(Dependencies);
    private readonly IDalamudPluginInterface pi;
    private readonly ICommandManager commands;
    private readonly IClientState client;
    private readonly IFramework framework;
    private readonly ITextureProvider textures;
    private readonly ConfigurationStore settings;
    private LocalizedFonts fonts;
    private string catalogGlyphs = "";
    private readonly HttpClient http = new(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Brotli
        })
        { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 1024 * 1024 };
    private readonly CancellationTokenSource stop = new();
    private readonly CancellationTokenRegistration shutdown, unloading;
    private readonly Catalog catalog;
    private readonly Dictionary<Entry, Task<string?>> icons = [];
    private Dictionary<string, Version> installed = [];
    private Dictionary<string, IExposedPlugin> loaded = [];
    private readonly HashSet<string> expandedRows = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool installedChanged = true;
    private Task<CatalogResult>? pending;
    private Snapshot? snapshot;
    private RowView[]? rows;
    private string? rowLanguage;
    private TimeZoneInfo? rowTimeZone;
    private System.Globalization.CultureInfo? rowCulture;
    private ImFontPtr rowFont;
    private float rowWrap, rowFontSize;
    private bool open;
    private string status = "";

    public Plugin(IDalamudPluginInterface pi, ICommandManager commands, IClientState client, IFramework framework,
        ITextureProvider textures, IGameLifecycle lifecycle, IPluginLog log)
    {
        this.pi = pi;
        this.commands = commands;
        this.client = client;
        this.framework = framework;
        this.textures = textures;
        catalog = new(Path.Combine(pi.ConfigDirectory.FullName, "cache"), http);
        settings = new(pi.ConfigFile.FullName, (key, ex) => log.Warning(ex, "{Status}", key));
        var code = Loc.Resolve(settings.Value.Language, client.ClientLanguage, pi.UiLanguage);
        if (settings.Value.Language != code) settings.Edit(c => c.Language = code);
        fonts = CreateFonts("");
        commands.AddHandler(Command, new CommandInfo((_, _) => Open()) { HelpMessage = OpenCommand.Description.Get(code) });
        pi.UiBuilder.OpenMainUi += Open;
        pi.UiBuilder.OpenConfigUi += Open;
        pi.UiBuilder.Draw += Draw;
        pi.ActivePluginsChanged += Changed;
        client.Logout += Logout;
        framework.Update += Update;
        shutdown = lifecycle.GameShuttingDownToken.Register(settings.Flush);
        unloading = lifecycle.DalamudUnloadingToken.Register(settings.Flush);
    }

    private string T(string key) => Loc.Get(settings.Value.Language, key);
    private void Open()
    {
        if (!open) Refresh(false);
        open = true;
        installedChanged = true;
    }

    private void Refresh(bool force)
    {
        if (pending != null || (!force && snapshot?.IsFresh() == true)) return;
        var previous = snapshot;
        pending = Task.Run(() => catalog.Load(previous, force, stop.Token));
        status = "Loading";
        if (force)
        {
            foreach (var pair in icons.Where(x => x.Value.IsCompletedSuccessfully && x.Value.Result == null).ToArray())
                icons.Remove(pair.Key);
        }
    }

    private void Changed(IActivePluginsChangedEventArgs _) => installedChanged = true;
    private void Logout(int _, int __) => settings.Flush();
    private void Update(IFramework _)
    {
        settings.Tick();
        if (pending is { IsCompleted: true })
        {
            try
            {
                var result = pending.GetAwaiter().GetResult();
                if (!ReferenceEquals(result.Data.Entries, snapshot?.Entries))
                {
                    UpdateCatalogFonts(result.Data.Entries);
                    rows = null;
                    var current = result.Data.Entries.ToHashSet();
                    foreach (var key in icons.Where(x => x.Value.IsCompleted && !current.Contains(x.Key)).Select(x => x.Key).ToArray())
                        icons.Remove(key);
                }
                snapshot = result.Data;
                status = result.Offline ? "Offline" : "";
            }
            catch (Exception) { status = "FetchError"; }
            pending = null;
        }
        if (open && installedChanged)
        {
            installedChanged = false;
            var groups = pi.InstalledPlugins.ToLookup(p => p.InternalName, StringComparer.OrdinalIgnoreCase);
            loaded = groups.Select(g => g.Where(p => p.IsLoaded).MaxBy(p => p.Version)).OfType<IExposedPlugin>()
                .ToDictionary(p => p.InternalName, StringComparer.OrdinalIgnoreCase);
            installed = groups
                .ToDictionary(g => g.Key, g => g.Max(x => x.Version)!, StringComparer.OrdinalIgnoreCase);
            rows = null;
        }
    }

    private LocalizedFonts CreateFonts(string catalogText) => new(pi.UiBuilder.FontAtlas,
        KnownEntries.Items.Values.Select(x => x.Japanese).Append(catalogText)
            .Concat(Loc.Codes.Select(commandsTab.GetFontText)));

    private void UpdateCatalogFonts(Entry[] entries)
    {
        var text = string.Concat(entries.Select(e => string.Concat(e.Name, e.Punchline, e.Description)));
        var glyphs = new string(text.Distinct().Order().ToArray());
        if (catalogGlyphs == glyphs) return;
        var next = CreateFonts(glyphs);
        fonts.Dispose();
        fonts = next;
        catalogGlyphs = glyphs;
    }

    private void Draw()
    {
        if (!open) return;
        using var font = fonts.Push(settings.Value.Language);
        ImGui.SetNextWindowSize(new Vector2(830, 620), ImGuiCond.FirstUseEver);
        if (ImGui.Begin("RoxyzsPortal###RoxyzsPortal", ref open) && ImGui.BeginTabBar("tabs"))
        {
            if (ImGui.BeginTabItem(T("Plugins") + "###Catalog"))
            {
                DrawCatalog();
                ImGui.EndTabItem();
            }
            var code = settings.Value.Language ?? "en";
            StandardPluginTabs.DrawStandardTrailingTabs(T("Settings"), "Settings", DrawSettings,
                T("Language"), DrawLanguage, T("Support"), () => StandardPluginTabs.DrawSupportContent(
                T("SupportHeading"), T("SupportBody"), T("Recipient"), T("SupportButton")),
                infoLabel: StandardPluginInfo.Title(code),
                drawInfo: Dependencies.Length == 0 ? null : () => info.Draw(pi, code),
                commandsLabel: StandardPluginCommands.Title(code),
                drawCommands: () => commandsTab.Draw(code));
            ImGui.EndTabBar();
        }
        ImGui.End();
    }

    private void DrawCatalog()
    {
        ImGui.BeginDisabled(pending != null);
        if (ImGui.Button(T("Refresh"))) Refresh(true);
        ImGui.EndDisabled();
        if (status.Length != 0) { ImGui.SameLine(); ImGui.TextWrapped(T(status)); }
        if (snapshot == null) return;

        if (snapshot.Entries.Length == 0) ImGui.TextUnformatted(T("Empty"));
        if (ImGui.BeginChild("entries"))
        {
            var padding = ImGui.GetStyle().FramePadding;
            float line = ImGui.GetTextLineHeight();
            float width = Math.Max(1, ImGui.GetContentRegionAvail().X);
            float icon = Math.Min(3 * line, width / 4);
            float offset = padding.X + icon + ImGui.GetStyle().ItemSpacing.X;
            float wrap = Math.Max(1, width - offset - padding.X - line);
            var font = ImGui.GetFont();
            float size = ImGui.GetFontSize();
            if (rows == null || rowLanguage != settings.Value.Language ||
                rowTimeZone != TimeZoneInfo.Local || !ReferenceEquals(rowCulture, System.Globalization.CultureInfo.CurrentCulture))
            {
                rows = Array.ConvertAll(snapshot.Entries, PrepareRow);
                rowLanguage = settings.Value.Language;
                rowTimeZone = TimeZoneInfo.Local;
                rowCulture = System.Globalization.CultureInfo.CurrentCulture;
                rowWrap = 0;
            }
            if (rowWrap != wrap || rowFont != font || rowFontSize != size)
            {
                foreach (var view in rows) view.Measure(wrap);
                rowWrap = wrap;
                rowFont = font;
                rowFontSize = size;
            }
            foreach (var view in rows)
            {
                ImGui.PushID(view.Entry.InternalName);
                DrawRow(view, width, icon, offset, padding, line);
                ImGui.PopID();
            }
        }
        ImGui.EndChild();
    }

    private sealed class RowView(Entry entry, Version? version, bool update, string title, string summary, string dates)
    {
        public Entry Entry { get; } = entry;
        public Version? Version { get; } = version;
        public bool Update { get; } = update;
        public string Title { get; } = title;
        public string Summary { get; } = summary;
        public string Dates { get; } = dates;
        public float TitleHeight { get; private set; }
        public float SummaryHeight { get; private set; }
        public float TextHeight { get; private set; }
        public ISharedImmediateTexture? Texture { get; set; }

        public void Measure(float wrap)
        {
            TitleHeight = ImGui.CalcTextSize(Title, false, wrap).Y;
            SummaryHeight = ImGui.CalcTextSize(Summary, false, wrap).Y;
            TextHeight = TitleHeight + SummaryHeight + ImGui.CalcTextSize(Dates, false, wrap).Y;
        }
    }

    private RowView PrepareRow(Entry row)
    {
        installed.TryGetValue(row.InternalName, out var version);
        bool update = version != null && version < row.AssemblyVersion;
        string state = T(version == null ? "NotInstalled" : update ? "UpdateAvailable" : "Installed");
        KnownEntries.Items.TryGetValue(row.InternalName, out var known);
        string summary = settings.Value.Language == "ja" && known.Version == row.AssemblyVersion.ToString()
            ? known.Japanese : row.Punchline ?? row.Description ?? "—";
        string title = $"{row.Name}   {row.AssemblyVersion}   ·   {state}";
        string dates = $"{T("Created")}  {Date(row.CreatedAt ?? known.Created)}      {T("Updated")}  {Date(row.LastUpdate)}";
        return new RowView(row, version, update, title, summary, dates);
    }

    private void DrawRow(RowView view, float width, float icon, float offset, Vector2 padding, float line)
    {
        var row = view.Entry;
        ImGui.Separator();
        var start = ImGui.GetCursorScreenPos();
        float height = Math.Max(icon, view.TextHeight) + 2 * padding.Y;
        bool expanded = expandedRows.Contains(row.InternalName);
        if (ImGui.Selectable("##entry", expanded, ImGuiSelectableFlags.None, new Vector2(width, height)))
        {
            expanded = !expanded;
            if (expanded) expandedRows.Add(row.InternalName);
            else expandedRows.Remove(row.InternalName);
        }
        if (ImGui.IsItemVisible())
        {
            DrawIcon(view, start + new Vector2(padding.X, (height - icon) / 2), new Vector2(icon));
            var draw = ImGui.GetWindowDrawList();
            var pos = start + new Vector2(offset, padding.Y);
            var normal = ImGui.GetColorU32(ImGuiCol.Text);
            var center = start + new Vector2(width - padding.X - line * 0.4f, height / 2);
            float r = line * 0.22f;
            var tip = expanded ? new Vector2(0, r) : new Vector2(r, 0);
            var edge = expanded ? new Vector2(r, 0) : new Vector2(0, r);
            draw.AddTriangleFilled(center - tip - edge, center - tip + edge, center + tip, normal);
            draw.AddText(rowFont, rowFontSize, pos, normal, view.Title, rowWrap);
            pos.Y += view.TitleHeight;
            draw.AddText(rowFont, rowFontSize, pos, normal, view.Summary, rowWrap);
            pos.Y += view.SummaryHeight;
            draw.AddText(rowFont, rowFontSize, pos, expanded ? normal : ImGui.GetColorU32(ImGuiCol.TextDisabled), view.Dates, rowWrap);
        }
        if (!expanded) return;
        ImGui.Indent();
        if (!string.IsNullOrWhiteSpace(row.Description) && row.Description != view.Summary)
            ImGui.TextWrapped(row.Description);
        var version = view.Version;
        bool update = view.Update;
        if (version == null || update)
        {
            if (ImGui.Button(T(update ? "Upgrade" : "Download")))
            {
                var page = update ? PluginInstallerOpenKind.UpdateablePlugins : PluginInstallerOpenKind.AllPlugins;
                if (!pi.OpenPluginInstallerTo(page, row.Name)) status = "OperationFailed";
            }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(T("Confirm"));
        }
        if (row.InternalName != pi.InternalName && loaded.TryGetValue(row.InternalName, out var plugin) && plugin.IsLoaded)
        {
            bool main = plugin.HasMainUi;
            bool config = plugin.HasConfigUi;
            if (main && ImGui.Button(T("OpenMain"))) OpenTarget(plugin, false);
            if (main && config) ImGui.SameLine();
            if (config && ImGui.Button(T("Settings"))) OpenTarget(plugin, true);
        }
        ImGui.Unindent();
        ImGui.Spacing();
    }

    private void OpenTarget(IExposedPlugin plugin, bool config)
    {
        try
        {
            if (!plugin.IsLoaded) throw new InvalidOperationException();
            if (config) plugin.OpenConfigUi();
            else plugin.OpenMainUi();
        }
        catch (Exception)
        {
            status = "OpenFailed";
            installedChanged = true;
        }
    }

    private static string Date(long? seconds) => seconds is > 0 and <= 253402300799
        ? DateTimeOffset.FromUnixTimeSeconds(seconds.Value).LocalDateTime.ToString("yyyy-MM-dd HH:mm") : "—";

    private void DrawIcon(RowView view, Vector2 at, Vector2 size)
    {
        if (view.Texture == null)
        {
            var row = view.Entry;
            if (!icons.TryGetValue(row, out var task))
                icons[row] = task = Task.Run(() => catalog.Icon(row, stop.Token));
            if (task.IsCompletedSuccessfully && task.Result is { } path)
                view.Texture = textures.GetFromFile(path);
        }
        var draw = ImGui.GetWindowDrawList();
        if (view.Texture != null && view.Texture.TryGetWrap(out var image, out _))
            draw.AddImage(image.Handle, at, at + size);
        else
        {
            draw.AddRectFilled(at, at + size, 0xff554337, 5);
            draw.AddText(at + (size - ImGui.CalcTextSize("R")) / 2, 0xffe5d9ba, "R");
        }
    }

    private void DrawSettings()
    {
        ImGui.TextWrapped(T("Repo"));
        ImGui.TextWrapped(Catalog.Index);
        if (ImGui.Button(T("Copy"))) ImGui.SetClipboardText(Catalog.Index);
        if (settings.Notice.Length > 0)
        {
            ImGui.TextWrapped(T(settings.Notice));
            if (ImGui.Button(T("Retry"))) settings.Retry();
        }
    }

    private void DrawLanguage()
    {
        var code = StandardPluginTabs.DrawLanguageSelector(T("Language"), T("LangHelp"), settings.Value.Language ?? "en");
        if (code != null) settings.Edit(c => c.Language = code);
    }

    public void Dispose()
    {
        framework.Update -= Update;
        client.Logout -= Logout;
        pi.ActivePluginsChanged -= Changed;
        pi.UiBuilder.Draw -= Draw;
        pi.UiBuilder.OpenMainUi -= Open;
        pi.UiBuilder.OpenConfigUi -= Open;
        commands.RemoveHandler(Command);
        shutdown.Dispose();
        unloading.Dispose();
        stop.Cancel();
        var tasks = icons.Values.Cast<Task>().ToList();
        if (pending != null) tasks.Add(pending);
        try { Task.WhenAll(tasks).GetAwaiter().GetResult(); } catch (Exception) { }
        http.Dispose();
        stop.Dispose();
        fonts.Dispose();
        settings.Dispose();
    }
}
