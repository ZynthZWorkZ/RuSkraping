using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using RuSkraping.RUSKTorrent;
using RuSkraping.Models;

namespace RuSkraping;

/// <summary>
/// Interaction logic for DownloadManager.xaml
/// </summary>
public partial class DownloadManager : UserControl
{
    /// <summary>
    /// Raised when a download starts and the Downloads tab should be shown.
    /// </summary>
    public event EventHandler? ShowRequested;
    private ObservableCollection<TorrentDownload> _torrents;
    private TorrentEngine _torrentEngine;

    public DownloadManager()
    {
        try
        {
            ErrorLogger.LogMessage("DownloadManager: Initialization started", "INFO");
            
            InitializeComponent();
            
            ErrorLogger.LogMessage("DownloadManager: XAML initialized", "INFO");
            
            _torrents = new ObservableCollection<TorrentDownload>();
            TorrentsListView.ItemsSource = _torrents;
            
            ErrorLogger.LogMessage("DownloadManager: Creating TorrentEngine", "INFO");
            
            // Initialize BitTorrent engine
            _torrentEngine = new TorrentEngine();
            
            ErrorLogger.LogMessage("DownloadManager: TorrentEngine created successfully", "INFO");
            
            // Subscribe to engine events
            _torrentEngine.TorrentAdded += OnTorrentAdded;
            _torrentEngine.TorrentRemoved += OnTorrentRemoved;
            _torrentEngine.TorrentUpdated += OnTorrentUpdated;
            
            StatusText.Text = "RUSKTorrent Engine Ready - Full Download Capability!";
            
            ErrorLogger.LogMessage("DownloadManager: Initialization completed successfully", "INFO");
        }
        catch (Exception ex)
        {
            ErrorLogger.LogException(ex, "DownloadManager Constructor");
            MessageBox.Show(
                $"Failed to initialize Download Manager:\n\n{ex.Message}\n\n" +
                $"Check log file: {ErrorLogger.GetLogFilePath()}",
                "Initialization Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            throw;
        }
    }

    /// <summary>
    /// Parse a .torrent, add it to this manager, and start it.
    /// Files are saved under the user's Downloads folder.
    /// </summary>
    public async Task DownloadFromBytesAsync(byte[] torrentData, string sourceName)
    {
        var metadata = TorrentMetadata.Parse(torrentData);
        string infoHash = metadata.GetInfoHashString();

        var existing = _torrents.FirstOrDefault(t =>
            string.Equals(t.InfoHash, infoHash, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
            if (existing.State is TorrentState.Stopped or TorrentState.Paused or TorrentState.Error)
                await _torrentEngine.StartTorrentAsync(existing);

            RequestShow();
            StatusText.Text = $"Already in manager: {existing.Name}";
            return;
        }

        string downloads = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        Directory.CreateDirectory(downloads);

        string savePath = Path.Combine(downloads, SanitizeFolderName(metadata.Name));
        var torrent = await _torrentEngine.AddTorrentFromMetadataAsync(metadata, savePath);
        await _torrentEngine.StartTorrentAsync(torrent);

        RequestShow();
        StatusText.Text = $"Downloading: {torrent.Name}";
        ErrorLogger.LogMessage($"[DownloadManager] Started from search ({sourceName}): {torrent.Name} -> {savePath}", "INFO");
    }

    /// <summary>
    /// Stop the torrent engine. Called when the main window closes.
    /// </summary>
    public void Shutdown()
    {
        _torrentEngine?.Dispose();
    }

    private void RequestShow() => ShowRequested?.Invoke(this, EventArgs.Empty);

    private Window? HostWindow => Window.GetWindow(this) ?? Application.Current?.MainWindow;

    private void OnTorrentAdded(object? sender, TorrentDownload torrent)
    {
        Dispatcher.Invoke(() =>
        {
            _torrents.Add(torrent);
            StatusText.Text = $"Added: {torrent.Name}";
            UpdateEmptyState();
        });
    }

    private void OnTorrentRemoved(object? sender, TorrentDownload torrent)
    {
        Dispatcher.Invoke(() =>
        {
            _torrents.Remove(torrent);
            StatusText.Text = $"Removed: {torrent.Name}";
            UpdateEmptyState();
            UpdateQueueStatus();
        });
    }

    private void OnTorrentUpdated(object? sender, TorrentDownload torrent)
    {
        Dispatcher.Invoke(() =>
        {
            // Find the torrent in the collection and update it
            var existingTorrent = _torrents.FirstOrDefault(t => t.InfoHash == torrent.InfoHash);
            if (existingTorrent != null)
            {
                // The observable properties should automatically update the UI
                StatusText.Text = $"Updated: {torrent.Name} - {torrent.StateText} - {torrent.ProgressFormatted}";
            }
            UpdateQueueStatus();
        });
    }

    /// <summary>
    /// Updates the queue status text in the status bar.
    /// </summary>
    private void UpdateQueueStatus()
    {
        int downloading = _torrents.Count(t => t.State == TorrentState.Downloading);
        int queued = _torrents.Count(t => t.State == TorrentState.QueuedForDownload);
        int seeding = _torrents.Count(t => t.State == TorrentState.Seeding);

        var parts = new System.Collections.Generic.List<string>();
        if (downloading > 0) parts.Add($"{downloading} downloading");
        if (queued > 0) parts.Add($"{queued} queued");
        if (seeding > 0) parts.Add($"{seeding} seeding");

        QueueStatusText.Text = parts.Count > 0 ? string.Join(" · ", parts) : "Idle";

        long down = _torrents.Sum(t => (long)t.DownloadSpeed);
        long up = _torrents.Sum(t => (long)t.UploadSpeed);
        TotalDownloadSpeedRun.Text = $"{FormatBytes(down)}/s";
        TotalUploadSpeed.Text = $"↑ {FormatBytes(up)}/s";
    }

    private void UpdateEmptyState()
    {
        DownloadsEmptyState.Visibility = _torrents.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void AddTorrentButton_Click(object sender, RoutedEventArgs e)
    {
        var openFileDialog = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "Torrent files (*.torrent)|*.torrent|All files (*.*)|*.*",
            Title = "Select Torrent File"
        };

        if (openFileDialog.ShowDialog() == true)
        {
            try
            {
                AddTorrentButton.IsEnabled = false;
                StatusText.Text = "Parsing torrent file...";

                ErrorLogger.LogMessage($"[DownloadManager] Loading torrent file: {openFileDialog.FileName}", "INFO");

                // Step 1: Parse metadata only (don't add yet)
                var metadata = await _torrentEngine.ParseTorrentFileAsync(openFileDialog.FileName);
                ErrorLogger.LogMessage($"[DownloadManager] Torrent parsed: {metadata.Name} ({metadata.Files.Count} files, {FormatBytes(metadata.TotalSize)})", "INFO");

                // Step 2: Determine default save path
                string defaultSavePath;
                try
                {
                    defaultSavePath = System.IO.Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
                    if (!System.IO.Directory.Exists(defaultSavePath))
                        defaultSavePath = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                }
                catch
                {
                    defaultSavePath = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                }

                // Step 3: Show preview window
                var preview = new TorrentPreviewWindow(metadata, defaultSavePath);
                preview.Owner = HostWindow;

                StatusText.Text = "Review torrent details...";

                if (preview.ShowDialog() == true && preview.Confirmed)
                {
                    // Step 4: User confirmed — build save path and add
                    string savePath = System.IO.Path.Combine(preview.ChosenSavePath, SanitizeFolderName(metadata.Name));
                    ErrorLogger.LogMessage($"[DownloadManager] User confirmed add. Save path: {savePath}", "INFO");

                    var torrent = await _torrentEngine.AddTorrentFromMetadataAsync(metadata, savePath);
                    ErrorLogger.LogMessage($"[DownloadManager] Torrent added: {torrent.Name}", "INFO");

                    StatusText.Text = $"Added: {torrent.Name} — click Start to begin downloading";
                }
                else
                {
                    ErrorLogger.LogMessage("[DownloadManager] User cancelled torrent add", "INFO");
                    StatusText.Text = "Add torrent cancelled";
                }
            }
            catch (Exception ex)
            {
                ErrorLogger.LogException(ex, "[DownloadManager] AddTorrentButton_Click");
                MessageBox.Show($"Failed to add torrent:\n\n{ex.Message}\n\nCheck errors.log for details.", "Error", 
                    MessageBoxButton.OK, MessageBoxImage.Error);
                StatusText.Text = "Failed to load torrent";
            }
            finally
            {
                AddTorrentButton.IsEnabled = true;
            }
        }
    }

    private async void AddMagnetButton_Click(object sender, RoutedEventArgs e)
    {
        var inputDialog = new MagnetInputDialog();
        inputDialog.Owner = HostWindow;
        
        if (inputDialog.ShowDialog() == true)
        {
            string magnetLink = inputDialog.MagnetLink;
            
            try
            {
                AddMagnetButton.IsEnabled = false;
                StatusText.Text = "Parsing magnet link...";

                // Add magnet to engine
                var torrent = await _torrentEngine.AddTorrentFromMagnetAsync(magnetLink);

                // Show success message with magnet metadata
                string message = $"🧲 Magnet Link Loaded Successfully!\n\n" +
                                $"Name: {torrent.Name}\n" +
                                $"Info Hash: {torrent.InfoHash}\n";
                
                if (torrent.TotalSize > 0)
                {
                    message += $"Size: {torrent.TotalSizeFormatted}\n";
                }

                message += $"\nThe magnet link has been parsed and loaded.\n" +
                          $"Note: Magnet downloads require DHT (not yet implemented).\n" +
                          $"For now, use .torrent files to test downloading.";

                MessageBox.Show(message, "Magnet Added", MessageBoxButton.OK, MessageBoxImage.Information);
                
                StatusText.Text = $"Loaded magnet: {torrent.Name}";
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Failed to add magnet link:\n\n{ex.Message}\n\nMake sure the magnet link is valid.\nFormat: magnet:?xt=urn:btih:...", 
                    "Error", MessageBoxButton.OK, MessageBoxImage.Error);
                StatusText.Text = "Failed to load magnet link";
            }
            finally
            {
                AddMagnetButton.IsEnabled = true;
            }
        }
    }

    private async void StartButton_Click(object sender, RoutedEventArgs e)
    {
        if (TorrentsListView.SelectedItem is TorrentDownload torrent)
        {
            try
            {
                StartButton.IsEnabled = false;
                
                ErrorLogger.LogMessage($"[DownloadManager] User clicked Start for torrent: {torrent.Name}", "INFO");

                // If no save path was set (e.g. legacy add or magnet), prompt now
                if (string.IsNullOrWhiteSpace(torrent.SavePath) || !IsPathReasonable(torrent.SavePath))
                {
                    string initialPath;
                    try
                    {
                        initialPath = System.IO.Path.Combine(
                            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
                        if (!System.IO.Directory.Exists(initialPath))
                            initialPath = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                    }
                    catch
                    {
                        initialPath = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                    }
                    
                    var folderDialog = new System.Windows.Forms.FolderBrowserDialog
                    {
                        Description = $"Choose where to save: {torrent.Name}",
                        ShowNewFolderButton = true,
                        SelectedPath = initialPath
                    };

                    ErrorLogger.LogMessage($"[DownloadManager] Showing folder browser dialog...", "INFO");
                    var dialogResult = folderDialog.ShowDialog();
                    
                    if (dialogResult != System.Windows.Forms.DialogResult.OK)
                    {
                        ErrorLogger.LogMessage("[DownloadManager] User cancelled save location dialog", "INFO");
                        StatusText.Text = "Download cancelled - no save location selected";
                        return;
                    }

                    string savePath = System.IO.Path.Combine(folderDialog.SelectedPath, SanitizeFolderName(torrent.Name));
                    torrent.SavePath = savePath;
                    ErrorLogger.LogMessage($"[DownloadManager] Save path set: {savePath}", "INFO");
                }

                ErrorLogger.LogMessage($"[DownloadManager] Starting download to: {torrent.SavePath}", "INFO");
                StatusText.Text = $"Starting download: {torrent.Name}...";
                await _torrentEngine.StartTorrentAsync(torrent);
                StatusText.Text = $"Downloading: {torrent.Name}";
            }
            catch (Exception ex)
            {
                ErrorLogger.LogException(ex, "[DownloadManager] StartButton_Click");
                MessageBox.Show($"Failed to start torrent:\n\n{ex.Message}\n\nCheck errors.log for details.", "Error", 
                    MessageBoxButton.OK, MessageBoxImage.Error);
                StatusText.Text = $"Error starting download";
            }
            finally
            {
                StartButton.IsEnabled = true;
            }
        }
        else
        {
            MessageBox.Show("Please select a torrent first.", "No Selection", 
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private async void StartAllButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            StartAllButton.IsEnabled = false;
            StatusText.Text = "Starting all torrents...";
            ErrorLogger.LogMessage("[DownloadManager] User clicked Start All", "INFO");

            // Prompt for a common save location for any torrents that don't have a save path yet
            var torrentsNeedingPath = _torrents
                .Where(t => (t.State == TorrentState.Stopped || t.State == TorrentState.Paused || t.State == TorrentState.Error)
                    && (string.IsNullOrWhiteSpace(t.SavePath) || !IsPathReasonable(t.SavePath)))
                .ToList();

            if (torrentsNeedingPath.Count > 0)
            {
                string initialPath;
                try
                {
                    initialPath = System.IO.Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
                    if (!System.IO.Directory.Exists(initialPath))
                        initialPath = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                }
                catch
                {
                    initialPath = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                }

                var folderDialog = new System.Windows.Forms.FolderBrowserDialog
                {
                    Description = $"Choose base download folder for {torrentsNeedingPath.Count} torrent(s)",
                    ShowNewFolderButton = true,
                    SelectedPath = initialPath
                };

                if (folderDialog.ShowDialog() != System.Windows.Forms.DialogResult.OK)
                {
                    StatusText.Text = "Start All cancelled";
                    return;
                }

                foreach (var t in torrentsNeedingPath)
                {
                    t.SavePath = System.IO.Path.Combine(folderDialog.SelectedPath, SanitizeFolderName(t.Name));
                }
            }

            await _torrentEngine.StartAllTorrentsAsync();
            StatusText.Text = "All torrents started / queued";
            UpdateQueueStatus();
        }
        catch (Exception ex)
        {
            ErrorLogger.LogException(ex, "[DownloadManager] StartAllButton_Click");
            MessageBox.Show($"Failed to start all torrents:\n\n{ex.Message}", "Error",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            StartAllButton.IsEnabled = true;
        }
    }

    /// <summary>
    /// Returns true if the path looks reasonable (not the internal default placeholder).
    /// </summary>
    private static bool IsPathReasonable(string path)
    {
        // If the path contains the %APPDATA% RuSkraping default, it's the placeholder — prompt the user
        return !string.IsNullOrEmpty(path) 
            && !path.Contains("RuSkraping", StringComparison.OrdinalIgnoreCase)
            || path.Contains("Downloads", StringComparison.OrdinalIgnoreCase);
    }

    private string SanitizeFolderName(string name)
    {
        // Remove invalid characters from folder name
        var invalid = System.IO.Path.GetInvalidFileNameChars();
        foreach (char c in invalid)
        {
            name = name.Replace(c, '_');
        }
        return name;
    }

    private async void PauseButton_Click(object sender, RoutedEventArgs e)
    {
        if (TorrentsListView.SelectedItem is TorrentDownload torrent)
        {
            try
            {
                await _torrentEngine.PauseTorrentAsync(torrent);
                StatusText.Text = $"Paused: {torrent.Name}";
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Failed to pause torrent:\n{ex.Message}", "Error", 
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    private async void StopButton_Click(object sender, RoutedEventArgs e)
    {
        if (TorrentsListView.SelectedItem is TorrentDownload torrent)
        {
            try
            {
                await _torrentEngine.StopTorrentAsync(torrent);
                StatusText.Text = $"Stopped: {torrent.Name}";
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Failed to stop torrent:\n{ex.Message}", "Error", 
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    private async void RemoveButton_Click(object sender, RoutedEventArgs e)
    {
        if (TorrentsListView.SelectedItem is TorrentDownload torrent)
        {
            var result = MessageBox.Show(
                $"Remove '{torrent.Name}'?\n\nDo you want to delete the downloaded data as well?\n(Currently no data to delete - Phase 0)",
                "Remove Torrent",
                MessageBoxButton.YesNoCancel,
                MessageBoxImage.Question);

            if (result == MessageBoxResult.Yes || result == MessageBoxResult.No)
            {
                bool deleteData = result == MessageBoxResult.Yes;
                
                try
                {
                    await _torrentEngine.RemoveTorrentAsync(torrent, deleteData);
                    StatusText.Text = deleteData 
                        ? $"Removed {torrent.Name} (and would delete data if any existed)" 
                        : $"Removed {torrent.Name}";
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"Failed to remove torrent:\n{ex.Message}", "Error", 
                        MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
        }
    }

    private void TorrentsListView_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        bool hasSelection = TorrentsListView.SelectedItem != null;
        
        StartButton.IsEnabled = hasSelection;
        PauseButton.IsEnabled = hasSelection;
        StopButton.IsEnabled = hasSelection;
        RemoveButton.IsEnabled = hasSelection;
        ViewDetailsButton.IsEnabled = hasSelection;
    }

    private void TorrentsListView_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (TorrentsListView.SelectedItem is TorrentDownload torrent)
        {
            ShowTorrentDetails(torrent);
        }
    }

    private void ViewDetailsButton_Click(object sender, RoutedEventArgs e)
    {
        if (TorrentsListView.SelectedItem is TorrentDownload torrent)
        {
            ShowTorrentDetails(torrent);
        }
    }

    private void ShowTorrentDetails(TorrentDownload torrent)
    {
        var detailsWindow = new TorrentDetailsWindow(torrent);
        detailsWindow.Owner = HostWindow;
        detailsWindow.ShowDialog();
    }

    /// <summary>
    /// Public method to add magnet from external sources (like MainWindow)
    /// </summary>
    public async void AddMagnet(string magnetUri)
    {
        try
        {
            StatusText.Text = "Loading magnet link...";
            var torrent = await _torrentEngine.AddTorrentFromMagnetAsync(magnetUri);
            StatusText.Text = $"Loaded magnet: {torrent.Name}";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Failed to load magnet link:\n\n{ex.Message}", "Error", 
                MessageBoxButton.OK, MessageBoxImage.Error);
            StatusText.Text = "Failed to load magnet";
        }
    }

    /// <summary>
    /// Public method to add torrent from URL — shows preview before adding.
    /// </summary>
    public async void AddTorrentFromUrl(string downloadUrl)
    {
        try
        {
            StatusText.Text = "Downloading torrent file...";
            
            // Download the .torrent file
            using var httpClient = new System.Net.Http.HttpClient();
            var torrentData = await httpClient.GetByteArrayAsync(downloadUrl);
            
            StatusText.Text = "Parsing torrent file...";
            var metadata = RUSKTorrent.TorrentMetadata.Parse(torrentData);

            // Enrich with public trackers
            if (metadata.Trackers.Count < 5)
            {
                var publicTrackers = RUSKTorrent.PublicTrackers.GetPublicTrackers();
                foreach (var tracker in publicTrackers)
                    if (!metadata.Trackers.Contains(tracker))
                        metadata.Trackers.Add(tracker);
            }

            // Default save path
            string defaultSavePath;
            try
            {
                defaultSavePath = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
                if (!System.IO.Directory.Exists(defaultSavePath))
                    defaultSavePath = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            }
            catch
            {
                defaultSavePath = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            }

            // Show preview
            var preview = new TorrentPreviewWindow(metadata, defaultSavePath);
            preview.Owner = HostWindow;
            StatusText.Text = "Review torrent details...";

            if (preview.ShowDialog() == true && preview.Confirmed)
            {
                string savePath = System.IO.Path.Combine(preview.ChosenSavePath, SanitizeFolderName(metadata.Name));
                var torrent = await _torrentEngine.AddTorrentFromMetadataAsync(metadata, savePath);
                StatusText.Text = $"Added: {torrent.Name} — click Start to begin downloading";
            }
            else
            {
                StatusText.Text = "Add torrent cancelled";
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Failed to load torrent from URL:\n\n{ex.Message}", "Error", 
                MessageBoxButton.OK, MessageBoxImage.Error);
            StatusText.Text = "Failed to load torrent";
        }
    }

    private static string FormatBytes(long bytes)
    {
        string[] sizes = { "B", "KB", "MB", "GB", "TB" };
        double len = bytes;
        int order = 0;
        while (len >= 1024 && order < sizes.Length - 1)
        {
            order++;
            len /= 1024;
        }
        return $"{len:0.##} {sizes[order]}";
    }
}
