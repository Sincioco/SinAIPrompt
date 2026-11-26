using System.IO;
using System.Windows;
using System.Windows.Controls;
using SinAIPrompt.Core;

namespace SinAIPrompt;

// Window commands coordinate project navigation with the existing document and Explorer views.
public partial class MainWindow
{
    bool projectMoveInProgress;
    string ProjectParent => Explorer.ExplorerMode && Directory.Exists(Explorer.WorkingFolder) ? Explorer.WorkingFolder
        : ActiveDocument?.Path is string path ? Path.GetDirectoryName(path)! : Preferences.AutoSaveDirectory;
    internal MenuItem CreateProjectMenu(IReadOnlyList<object> selection) => PromptProjectUi.Menu(this, Preferences, selection,
        ProjectParent, MoveProjectsFromUi, ProjectsChanged);
    void ProjectsChanged()
    {
        foreach (var window in Application.Current.Windows.OfType<MainWindow>())
        {
            window.RefreshProjectMembership();
            window.Explorer.QueueRefresh();
        }
        App.Current.MarkChanged();
    }
    async void CreateProjectClick(object sender, RoutedEventArgs e)
    {
        if (await PromptProjectUi.CreateAsync(this, Preferences, ProjectParent) != null) ProjectsChanged();
    }
    internal string? SelectedProjectFilter => documentVisibility.ProjectFilter;

    internal Task SelectProjectFilter(string? folder)
    {
        if (string.Equals(folder, SelectedProjectFilter, StringComparison.OrdinalIgnoreCase)) return Task.CompletedTask;
        documentVisibility.ProjectFilter = folder;
        RefreshNavigationVisibility();
        return Explorer.SetProjectScopeAsync(folder);
    }

    void RefreshProjectMembership()
    {
        if (SelectedProjectFilter != null) RefreshNavigationVisibility();
    }

    void RefreshNavigationVisibility()
    {
        documentVisibility.Refresh();
        Explorer.RefreshVisibility();
        bool invalidPreview = EditorHost.Content is ExplorerPreview preview && !documentVisibility.IsPathVisible(preview.FilePath);
        if (activeDocument == null || !documentVisibility.IsVisible(activeDocument) || invalidPreview)
            SelectVisibleDocument(activeDocument);
        UpdateTabWidths();
    }

    void SelectVisibleDocument(Document? preferred = null)
    {
        if (documentVisibility.VisibleDocument(preferred) is { } next) { ActiveDocument = next; return; }
        if (SelectedProjectFilter == null) { NewDocument(); return; }
        activeDocument = null;
        (EditorHost.Content as ExplorerPreview)?.Dispose();
        var empty = new Border { Child = new TextBlock { Text = "No open documents match this project filter.",
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } };
        empty.SetResourceReference(BackgroundProperty, "EditorBrush");
        EditorHost.Content = empty;
        ExternalNotice.Visibility = Visibility.Collapsed;
        Title = "Sin - AI Prompt";
        PositionStatus.Text = CountStatus.Text = "";
        CountStatus.ToolTip = ZoomStatus.Content = EncodingStatus.Content = NewlineStatus.Content = null;
        UpdateSearchStatus();
        PropertyChanged?.Invoke(this, new(nameof(ActiveDocument)));
    }
    void ProjectFilterMenuOpened(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource != sender) return;
        var openProjects = Documents.Where(doc => Preferences.ShowPrivateDocuments || !doc.IsPrivate)
            .Select(doc => doc.ProjectFolder).OfType<string>();
        PromptProjectUi.PopulateFilterMenu(ProjectFilterMenu, PromptProjects.Known(Preferences).Concat(openProjects),
            SelectedProjectFilter, SelectProjectFilter);
    }
    void ProjectMenuOpened(object sender, RoutedEventArgs e)
    {
        if (e.Source != sender) return;
        var target = (MenuItem)sender;
        var selection = Explorer.CombineSelection.Enabled && Explorer.CombineSelection.Items.Count > 0
            ? Explorer.CombineSelection.Items : ActiveDocument is { } document ? new object[] { document } : [];
        var menu = CreateProjectMenu(selection); target.Items.Clear();
        while (menu.Items.Count > 0) { var item = menu.Items[0]; menu.Items.RemoveAt(0); target.Items.Add(item); }
    }
    async Task MoveProjectsFromUi(IReadOnlyList<object> selection, string destination)
    {
        try { await MovePromptsToProject(selection, destination); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Move to Project", MessageBoxButton.OK, MessageBoxImage.Error); }
    }
    internal async Task MovePromptsToProject(IReadOnlyList<object> selection, string destination)
    {
        var windows = Application.Current.Windows.OfType<MainWindow>().ToArray();
        if (windows.Any(window => window.projectMoveInProgress || window.IsAnnotating)) throw new IOException("Finish the current image edit or project move first.");
        var paths = selection.Select(item => item switch { Document document => document.Path, PromptEntry { IsHtml: true } entry => entry.Path, _ => null }).ToArray();
        if (paths.Length == 0 || paths.Any(path => path == null)) throw new IOException("Select saved HTML prompts. Save new documents and uncheck other file types first.");
        var sources = paths.Select(path => Path.GetFullPath(path!)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (sources.Any(path => OpenReferences(Path.Combine(destination, Path.GetFileName(path))).Count > 0))
            throw new IOException("A destination file is already open. Choose another project or close that file first.");
        var references = sources.SelectMany(OpenReferences).ToArray();
        foreach (var window in windows) { window.fileOperationDepth++; window.projectMoveInProgress = true; }
        documentLoads++; OpenProgress.Visibility = Visibility.Visible; OpenProgress.IsIndeterminate = true;
        try
        {
            var progress = new Progress<(int Done, int Total)>(value =>
            {
                OpenProgress.IsIndeterminate = false; OpenProgress.Maximum = value.Total; OpenProgress.Value = value.Done;
                PositionStatus.Text = $"Moving to project: {value.Done}/{value.Total}";
            });
            var outcome = await PromptProjectSession.MoveAsync(sources, destination,
                references.Select(reference => new PromptProjectSession.OpenDocument(reference.Doc, () => reference.Window.editors.GetValueOrDefault(reference.Doc.Id))).ToArray(),
                DocumentParser(), progress, App.Current.MarkChanged);
            foreach (var result in outcome.Files)
            {
                Preferences.Recent.RemoveAll(path => string.Equals(path, result.SourcePath, StringComparison.OrdinalIgnoreCase));
                DocumentEmojis.Rename(Preferences, result.SourcePath, result.DestinationPath); AddRecent(result.DestinationPath);
            }
            foreach (var (window, document) in references) { window.noticedVersions.Remove(document.Id); window.autoSaveErrors.Remove(document.Id); }
            foreach (var window in windows)
            {
                window.Explorer.DocumentSelection.Clear(); window.Explorer.ExplorerSelection.Clear();
                window.ExternalNotice.Visibility = Visibility.Collapsed; window.UpdateStatus();
            }
            ProjectsChanged();
            var warnings = outcome.Files.Where(result => result.CleanupWarning != null).Select(result => "Recovery copy: " + result.CleanupWarning).Concat(outcome.RefreshWarnings).ToArray();
            if (warnings.Length > 0) MessageBox.Show(this, "The prompt files moved. Follow-up is needed:\n\n" + string.Join("\n", warnings), "Move to Project");
        }
        finally
        {
            foreach (var window in windows) { window.fileOperationDepth--; window.projectMoveInProgress = false; }
            OpenProgress.IsIndeterminate = true; if (--documentLoads == 0) OpenProgress.Visibility = Visibility.Collapsed;
            UpdateStatus();
        }
    }
}
