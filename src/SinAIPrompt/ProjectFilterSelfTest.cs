using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using SinAIPrompt.Core;

namespace SinAIPrompt;

internal static class ProjectFilterSelfTest
{
    internal static async Task Run(MainWindow window, string profile, Action<bool, string> check)
    {
        var settings = App.Current.Preferences;
        var explorer = window.Explorer;
        var original = window.ActiveDocument!;
        var originalDocuments = window.Documents.ToHashSet();
        var originalProjects = settings.ProjectFolders.ToList();
        var originalRecent = settings.Recent.ToList();
        var originalEmojis = new Dictionary<string, string>(settings.FileEmojis);
        string originalFolder = explorer.WorkingFolder, originalAutosave = settings.AutoSaveDirectory;
        bool originalMode = explorer.ExplorerMode, originalPrivacy = settings.ShowPrivateDocuments;
        string root = Path.Combine(profile, "filter projects");
        Directory.CreateDirectory(root);
        string first = PromptProjects.Create(root, "Writing");
        string second = PromptProjects.Create(root, "Review");
        string nested = Directory.CreateDirectory(Path.Combine(first, "Chapter")).FullName;
        string otherParent = Directory.CreateDirectory(Path.Combine(root, "Other parent")).FullName;
        string sameName = PromptProjects.Create(otherParent, "Writing");
        PromptProjects.Remember(settings, first);
        PromptProjects.Remember(settings, second);

        Document AddPrompt(string folder, string name)
        {
            string path = Path.Combine(folder, name + ".html");
            File.WriteAllText(path, "<p>" + name + "</p>");
            var document = TextFiles.Open(path);
            window.Documents.Add(document);
            return document;
        }
        MenuItem[] MenuEntries()
        {
            var menu = window.ProjectFilterMenu;
            menu.RaiseEvent(new RoutedEventArgs(MenuItem.SubmenuOpenedEvent, menu));
            return menu.Items.OfType<MenuItem>().ToArray();
        }
        async Task Choose(MenuItem item)
        {
            item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, item));
            await Dispatcher.Yield(DispatcherPriority.Background);
            string expectedFolder = item.Tag is string { Length: > 0 } folder ? folder : root;
            for (int i = 0; i < 200 && explorer.WorkingFolder != expectedFolder; i++) await Task.Delay(20);
        }
        bool OnlyVisible(params Document[] expected) =>
            window.Tabs.Items.Cast<Document>().ToHashSet().SetEquals(expected) &&
            window.DocumentList.Items.Cast<Document>().ToHashSet().SetEquals(expected);
        try
        {
            await explorer.SetFolderAsync(root);
            explorer.SetMode(false);
            settings.ShowPrivateDocuments = false;
            var nestedPrompt = AddPrompt(nested, "Opening chapter");
            var other = AddPrompt(sameName, "Other writing");
            var loose = AddPrompt(root, "Unassigned note");
            var privatePrompt = AddPrompt(first, "Private notes");
            privatePrompt.IsPrivate = true;
            string closedPath = Path.Combine(first, "Unopened.html");
            File.WriteAllText(closedPath, "<p>Unopened</p>");
            var items = MenuEntries();
            check(items.Length >= 5 && Equals(items[0].Header, "All") && Equals(items[1].Header, "Unassigned") &&
                  items[0].IsChecked && items.Any(item => Equals(item.Tag, sameName)),
                "Project menu starts with All and Unassigned and includes projects from open documents");
            int count = window.Documents.Count;
            await Choose(items.Single(item => Equals(item.Tag, first)));
            check(OnlyVisible(nestedPrompt) && window.ActiveDocument == nestedPrompt && window.Documents.Count == count,
                "Project selection filters both tabs and Document List by folder identity, including nested prompts and respecting privacy");
            check(MenuEntries().Single(item => Equals(item.Tag, first)).IsChecked,
                "Reopening Project marks the selected folder");
            explorer.SetMode(true);
            for (int i = 0; i < 200 && !explorer.Entries.Any(entry => entry.Path == closedPath); i++) await Task.Delay(20);
            var projectRows = explorer.Tree.Items.OfType<TreeViewItem>().Where(row => row.Visibility == Visibility.Visible)
                .Select(row => ((PromptEntry)row.Tag).Path).ToList();
            check(explorer.WorkingFolder == first && projectRows.Contains(closedPath) && !projectRows.Contains(privatePrompt.Path!) &&
                  !window.Documents.Any(doc => doc.Path == closedPath),
                "Prompt Explorer shows closed files in the selected project and honors private visibility without opening documents");
            explorer.SetMode(false);

            await Choose(MenuEntries().Single(item => Equals(item.Tag, second)));
            check(OnlyVisible() && window.CurrentView == null && window.ActiveDocument == null && window.Documents.Count == count,
                "Selecting a project without open prompts clears the document view without creating a draft");
            string markdown = Path.Combine(second, "reference.md");
            File.WriteAllText(markdown, "# Project reference");
            await window.OpenExplorerFile(markdown, CancellationToken.None);
            var preview = (ExplorerPreview)window.EditorHost.Content!;
            var browser = ScreenCaptureSelfTest.Controls(preview).OfType<Microsoft.Web.WebView2.Wpf.WebView2>().Single();
            await MarkdownImportSelfTest.WaitFor(browser, "document.querySelector('#preview')?.contentDocument?.querySelector('h1')?.textContent === 'Project reference'");
            check(window.ActiveDocument == null && window.Documents.Count == count,
                "A project with no active document can preview Markdown without creating a document");
            settings.AutoSaveDirectory = "";
            var draft = window.NewDocument();
            check(draft.Path == null && OnlyVisible(draft) && window.ActiveDocument == draft,
                "New in an empty project creates a visible unsaved project draft with autosave disabled");
            var snapshot = JsonSerializer.Deserialize<WindowSession>(JsonSerializer.Serialize(window.Snapshot()))!;
            check(snapshot.Documents.Single(doc => doc.Id == draft.Id).ProjectFolder == second,
                "An assigned draft retains its project folder in a recovery snapshot");
            var editor = window.CurrentView!;
            await editor.FirstPaint.WaitAsync(TimeSpan.FromSeconds(10));
            await editor.SetSourceAsync(true);
            editor.Editor.Text = "<p data-sin-style='title'>Review draft</p><p>Review content</p>";
            await Choose(MenuEntries()[1]);
            check(window.Tabs.Items.Contains(loose) && window.DocumentList.Items.Contains(loose) &&
                  !window.Tabs.Items.Contains(draft) && !window.DocumentList.Items.Contains(nestedPrompt),
                "Unassigned shows loose documents and excludes both saved and unsaved project members");
            check(await window.SaveDocument(draft) && Path.GetDirectoryName(draft.Path) == second &&
                  Path.GetFileName(draft.Path)!.EndsWith(" - Review draft.html", StringComparison.Ordinal) && File.ReadAllText(draft.Path!).Contains("Review content"),
                "An assigned draft's first title-based save uses its creation project after changing the filter");
            settings.AutoSaveDirectory = first;
            var unassigned = window.NewDocument();
            check(unassigned.Path != null && File.Exists(unassigned.Path) && unassigned.ProjectFolder == null && window.Tabs.Items.Contains(unassigned),
                "New in Unassigned stays outside projects even when the global autosave folder belongs to a project");

            await Choose(MenuEntries().Single(item => Equals(item.Tag, first)));
            settings.AutoSaveDirectory = root;
            var saved = window.NewDocument();
            check(saved.Path != null && Path.GetDirectoryName(saved.Path) == first && File.Exists(saved.Path) &&
                  OnlyVisible(nestedPrompt, saved) && window.ActiveDocument == saved,
                "A new autosaved document is created directly inside the selected project and appears in both views");
            await window.MovePromptsToProject([saved], second);
            check(OnlyVisible(nestedPrompt) && window.ActiveDocument == nestedPrompt && window.Documents.Contains(saved),
                "Moving the current document to another project immediately filters both views and selects a visible document");
            await Choose(MenuEntries()[0]);
            check(new[] { nestedPrompt, loose, other, draft, saved }.All(doc => window.Tabs.Items.Contains(doc) && window.DocumentList.Items.Contains(doc)) &&
                  !window.Tabs.Items.Contains(privatePrompt),
                "All restores documents from every project and keeps privacy preferences in effect");
        }
        finally
        {
            await Choose(MenuEntries()[0]);
            window.ActiveDocument = original;
            foreach (var document in window.Documents.Where(doc => !originalDocuments.Contains(doc)).ToArray()) window.RemoveDocument(document);
            settings.ShowPrivateDocuments = originalPrivacy;
            settings.ProjectFolders = originalProjects;
            settings.Recent = originalRecent;
            settings.FileEmojis = originalEmojis;
            settings.AutoSaveDirectory = originalAutosave;
            if (originalFolder.Length > 0) await explorer.SetFolderAsync(originalFolder);
            explorer.SetMode(originalMode);
        }
    }
}
