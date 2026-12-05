using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Automation.Peers;
using System.Windows.Media;
using System.Windows.Input;

namespace Lunokub;

internal enum LibraryStatus { Pending, Installed, Archive, MissingArchive, FilesReady }

internal sealed class LibraryTile(GameProfile profile, LibraryStatus status, bool canInstall) : INotifyPropertyChanged
{
    internal const string PinnedGroup = "★ Закреплённые";
    private string? installationStage;
    public GameProfile Profile { get; } = profile;
    public LibraryStatus Status { get; } = status;
    public bool CanInstall { get; } = canInstall;
    public event PropertyChangedEventHandler? PropertyChanged;
    public Geometry? InstallRing { get; private set; }
    public string PinActionText => LauncherLanguage.Text(Profile.IsPinned ? "Открепить сборку" : "Закрепить сборку");
    public bool IsArchive => Profile.Pack is not null;
    public bool IsPending => Status == LibraryStatus.Pending;
    public string ArtworkText => Profile.Pack?.Provider.ToString() ?? Profile.MinecraftVersion;
    public string StatusText => LauncherLanguage.Text(installationStage ?? (Status switch
    {
        LibraryStatus.Installed => "Установлено",
        LibraryStatus.Archive => "Архив скачан",
        LibraryStatus.MissingArchive => "Архив отсутствует",
        LibraryStatus.FilesReady => "Файлы сборки готовы",
        _ => "Не установлено"
    }));
    public string ActionText => LauncherLanguage.Text(Status == LibraryStatus.Installed ? "Запустить"
        : Status == LibraryStatus.Archive ? "Установить из архива" : "Установить");
    public string FolderActionText => LauncherLanguage.Text(IsArchive ? "Папка архива" : "Папка игры");
    public string GroupDetails => string.IsNullOrWhiteSpace(Profile.Group) ? "" : $"{LauncherLanguage.Text("Группа")} · {Profile.Group}";
    public string GroupName => Profile.Group?.Trim() ?? "";
    public string LibraryGroup => Profile.IsPinned ? PinnedGroup : GroupName;
    public Uri? Icon => CatalogArtwork.SafeUri(Profile.IconUrl);

    public void ShowProgress(VanillaInstaller.ProgressUpdate update)
    {
        installationStage = update.Stage;
        if (update.Total == 0)
            InstallRing = new EllipseGeometry(new Point(18, 18), 17, 17);
        else
        {
            double fraction = Math.Clamp((double)update.Completed / update.Total, 0.01, 0.9999);
            double angle = fraction * 2 * Math.PI;
            var geometry = new StreamGeometry();
            using (var context = geometry.Open())
            {
                context.BeginFigure(new Point(18, 1), false, false);
                context.ArcTo(new Point(18 + 17 * Math.Sin(angle), 18 - 17 * Math.Cos(angle)),
                    new Size(17, 17), 0, fraction > 0.5, SweepDirection.Clockwise, true, false);
            }
            geometry.Freeze();
            InstallRing = geometry;
        }
        PropertyChanged?.Invoke(this, new(nameof(StatusText)));
        PropertyChanged?.Invoke(this, new(nameof(InstallRing)));
    }
}

public partial class LibraryView : UserControl
{
    private readonly HashSet<string> collapsedGroups = new(StringComparer.CurrentCultureIgnoreCase);
    private bool updatingCollection;
    private Guid? runningProfile;
    private GameProfile? continueProfile;
    private LibraryTile[] allTiles = [];
    private string? collectionMessage;

    private LibraryTile? SelectedTile => ProfileCards.SelectedItem as LibraryTile;
    internal GameProfile? SelectedProfile => SelectedTile?.Profile;
    internal event Action<GameProfile?>? SelectionUpdated;
    internal event Action<GameProfile>? RunRequested;
    internal event Action<GameProfile>? InstallRequested;
    internal event Action<GameProfile>? ContinueRequested;
    internal event Action<GameProfile>? RepairRequested;
    internal event Action<GameProfile>? PinRequested;
    internal event Action<GameProfile>? RestoreBackupRequested;
    internal event Action<GameProfile>? RollbackRequested;
    internal event Action<GameProfile>? UpdatePackRequested;
    internal event Action<GameProfile>? FolderRequested;
    internal event Action<GameProfile>? EditRequested;
    internal event Action<GameProfile>? GroupRequested;
    internal event Action<GameProfile>? ExportRequested;
    internal event Action<GameProfile>? CopyRequested;
    internal event Action<GameProfile>? DeleteRequested;
    internal event Action<GameProfile>? ShortcutRequested;
    internal event Action? StopRequested;

    public LibraryView()
    {
        InitializeComponent();
    }

    internal void UpdateCollection(LibraryTile[] items, string? message, Guid? selectedId = null, bool reveal = false)
    {
        allTiles = items;
        collectionMessage = message;
        if (reveal && selectedId is not null && SearchBox.Text.Length > 0 &&
            allTiles.FirstOrDefault(tile => tile.Profile.Id == selectedId) is LibraryTile selected &&
            !MatchesSearch(selected, SearchBox.Text.Trim()))
        {
            updatingCollection = true;
            SearchBox.Clear();
            updatingCollection = false;
        }
        FilterCollection(selectedId, reveal);
    }

    private static bool MatchesSearch(LibraryTile tile, string query) =>
        tile.Profile.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
        tile.Profile.Summary.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
        tile.GroupName.Contains(query, StringComparison.CurrentCultureIgnoreCase);

    private void FilterCollection(Guid? selectedId = null, bool reveal = false)
    {
        selectedId ??= SelectedProfile?.Id;
        string query = SearchBox.Text.Trim();
        var ordered = allTiles.Where(tile => MatchesSearch(tile, query))
            .OrderByDescending(tile => tile.Profile.IsPinned)
            .ThenBy(tile => tile.GroupName, StringComparer.CurrentCultureIgnoreCase).ToArray();
        var selected = ordered.FirstOrDefault(tile => tile.Profile.Id == selectedId) ?? ordered.FirstOrDefault();
        if (reveal && selected is not null)
            collapsedGroups.Remove(selected.LibraryGroup);

        updatingCollection = true;
        try
        {
            SetMessage(CollectionStatus, collectionMessage);
            var view = new ListCollectionView(ordered);
            view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(LibraryTile.LibraryGroup))
            {
                StringComparison = StringComparison.CurrentCultureIgnoreCase
            });
            ProfileCards.ItemsSource = view;
            ProfileCards.SelectedItem = selected;
            EmptyLibrary.Visibility = ordered.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            EmptyLibraryText.Text = LauncherLanguage.Text(query.Length == 0
                ? "Добавьте версию Minecraft или сборку из каталога либо архива."
                : "Сборки по этому запросу не найдены.");
            if (reveal && selected is not null)
                ProfileCards.ScrollIntoView(selected);
        }
        finally
        {
            updatingCollection = false;
        }
    }

    private void SearchChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded || updatingCollection)
            return;
        FilterCollection();
        SelectionUpdated?.Invoke(SelectedProfile);
    }

    private void ClearSearchClicked(object sender, RoutedEventArgs e)
    {
        SearchBox.Clear();
        SearchBox.Focus();
    }

    private void SearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && SearchBox.Text.Length > 0)
        {
            SearchBox.Clear();
            e.Handled = true;
        }
    }

    internal void ShowInstallProgress(Guid id, VanillaInstaller.ProgressUpdate update) =>
        allTiles.FirstOrDefault(tile => tile.Profile.Id == id)?.ShowProgress(update);

    internal void ShowFolderError(string message) => SetMessage(DetailStatus, message);

    internal void SetContinueProfile(GameProfile? profile)
    {
        continueProfile = profile;
        ContinuePanel.Visibility = profile is null ? Visibility.Collapsed : Visibility.Visible;
        ContinuePanel.ToolTip = profile?.Name;
        ContinueName.Text = profile?.Name ?? "";
    }

    private void ContinueClicked(object sender, RoutedEventArgs e)
    {
        if (continueProfile is GameProfile profile)
            ContinueRequested?.Invoke(profile);
    }

    internal void SetBusy(bool busy, Guid? runningId)
    {
        runningProfile = runningId;
        ContinueAction.IsEnabled = !busy;
        PinAction.IsEnabled = RestoreBackupAction.IsEnabled = UpdatePackAction.IsEnabled = RollbackAction.IsEnabled = !busy;
        PrimaryAction.IsEnabled = InstallAction.IsEnabled = RepairAction.IsEnabled =
            ExportAction.IsEnabled = CopyAction.IsEnabled = DeleteAction.IsEnabled = !busy;
        StopAction.IsEnabled = runningId is not null && SelectedProfile?.Id == runningId;
    }

    internal void SetPanoramaSource(System.Windows.Media.ImageSource artwork) => DetailPanoramaBrush.ImageSource = artwork;

    internal void SetArtwork(bool showPanorama, bool compact)
    {
        DetailPanorama.Visibility = showPanorama ? Visibility.Visible : Visibility.Collapsed;
        DetailArtwork.Height = compact ? 48 : 64;
    }

    private void InitializeGroup(object sender, RoutedEventArgs e)
    {
        if (sender is Expander { DataContext: CollectionViewGroup { Name: string name } } group)
        {
            group.Header = name switch
            {
                LibraryTile.PinnedGroup => LauncherLanguage.Text("Закреплённые"),
                "" => LauncherLanguage.Text("Без группы"),
                _ => name
            };
            group.IsExpanded = !collapsedGroups.Contains(name);
        }
    }

    private void GroupExpansionChanged(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource != sender ||
            sender is not Expander { IsLoaded: true, DataContext: CollectionViewGroup { Name: string name } } group)
            return;

        if (group.IsExpanded)
            collapsedGroups.Remove(name);
        else
            collapsedGroups.Add(name);
    }

    private void SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var tile = SelectedTile;
        UpdateSelection(tile);
        if (!updatingCollection)
            SelectionUpdated?.Invoke(tile?.Profile);
    }

    private void UpdateSelection(LibraryTile? tile)
    {
        Details.DataContext = tile;
        Details.Visibility = tile is null ? Visibility.Collapsed : Visibility.Visible;
        NoSelection.Visibility = tile is null ? Visibility.Visible : Visibility.Collapsed;
        PrimaryAction.Visibility = tile is { CanInstall: true, Status: LibraryStatus.Installed } ? Visibility.Visible : Visibility.Collapsed;
        InstallAction.Visibility = tile is { CanInstall: true, Status: not LibraryStatus.Installed } ? Visibility.Visible : Visibility.Collapsed;
        RepairAction.Visibility = tile?.Status == LibraryStatus.Installed ? Visibility.Visible : Visibility.Collapsed;
        UpdatePackAction.Visibility = tile?.Profile.InstalledPack is { ProjectId.Length: > 0 } ? Visibility.Visible : Visibility.Collapsed;
        RestoreBackupAction.Visibility = tile?.Profile.HasBackup == true ? Visibility.Visible : Visibility.Collapsed;
        RollbackAction.Visibility = tile?.Profile.BackupOwnerId is Guid previous &&
            (tile.Profile.HasBackup || allTiles.Any(item => item.Profile.Id == previous))
            ? Visibility.Visible : Visibility.Collapsed;
        StopAction.IsEnabled = runningProfile is not null && tile?.Profile.Id == runningProfile;
        SetMessage(DetailStatus, null);
    }

    private void Run(object sender, RoutedEventArgs e)
    {
        if (SelectedTile is LibraryTile { CanInstall: true, Status: LibraryStatus.Installed } tile)
            RunRequested?.Invoke(tile.Profile);
    }

    private void Install(object sender, RoutedEventArgs e)
    {
        if (SelectedTile is LibraryTile { CanInstall: true, Status: not LibraryStatus.Installed } tile)
            InstallRequested?.Invoke(tile.Profile);
    }

    private void Repair(object sender, RoutedEventArgs e)
    {
        if (SelectedTile is LibraryTile { Status: LibraryStatus.Installed } tile)
            RepairRequested?.Invoke(tile.Profile);
    }

    private void OpenFolder(object sender, RoutedEventArgs e)
    {
        if (SelectedTile is LibraryTile tile)
            FolderRequested?.Invoke(tile.Profile);
    }

    private void EditProfile(object sender, RoutedEventArgs e)
    {
        if (SelectedTile is LibraryTile tile)
            EditRequested?.Invoke(tile.Profile);
    }

    private void EditGroup(object sender, RoutedEventArgs e) => InvokeSelected(GroupRequested);
    private void Pin(object sender, RoutedEventArgs e) => InvokeSelected(PinRequested);
    private void RestoreBackup(object sender, RoutedEventArgs e) => InvokeSelected(RestoreBackupRequested);
    private void Rollback(object sender, RoutedEventArgs e) => InvokeSelected(RollbackRequested);
    private void UpdatePack(object sender, RoutedEventArgs e) => InvokeSelected(UpdatePackRequested);
    private void Export(object sender, RoutedEventArgs e) => InvokeSelected(ExportRequested);
    private void Copy(object sender, RoutedEventArgs e) => InvokeSelected(CopyRequested);
    private void Delete(object sender, RoutedEventArgs e) => InvokeSelected(DeleteRequested);
    private void CreateShortcut(object sender, RoutedEventArgs e) => InvokeSelected(ShortcutRequested);
    private void Stop(object sender, RoutedEventArgs e) => StopRequested?.Invoke();

    private void InvokeSelected(Action<GameProfile>? action)
    {
        if (SelectedProfile is GameProfile profile)
            action?.Invoke(profile);
    }

    private static void SetMessage(TextBlock target, string? message)
    {
        target.Text = message ?? "";
        target.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
        if (target.IsVisible)
        {
            (UIElementAutomationPeer.FromElement(target) ?? UIElementAutomationPeer.CreatePeerForElement(target))
                ?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }
    }
}
