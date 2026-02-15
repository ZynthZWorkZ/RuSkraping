using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Input;
using RuSkraping.RUSKTorrent;

namespace RuSkraping;

/// <summary>
/// Torrent preview / "Add Torrent" dialog — shown before a torrent is added.
/// Displays all metadata (name, size, files, trackers, pieces) and lets
/// the user choose a download location, similar to uTorrent / Transmission.
/// </summary>
public partial class TorrentPreviewWindow : Window
{
    private readonly TorrentMetadata _metadata;
    private string _savePath;

    /// <summary>
    /// True when the user clicks "Add Torrent".
    /// </summary>
    public bool Confirmed { get; private set; }

    /// <summary>
    /// The save path the user chose (or the default).
    /// </summary>
    public string ChosenSavePath => _savePath;

    public TorrentPreviewWindow(TorrentMetadata metadata, string defaultSavePath)
    {
        InitializeComponent();

        _metadata = metadata ?? throw new ArgumentNullException(nameof(metadata));
        _savePath = defaultSavePath;

        LoadMetadata();
    }

    // ═══════════════════════════════════════════════════════
    //  LOAD METADATA INTO UI
    // ═══════════════════════════════════════════════════════

    private void LoadMetadata()
    {
        // Name + hash
        TorrentNameText.Text  = _metadata.Name;
        TorrentHashText.Text  = _metadata.GetInfoHashString();

        // Stat cards
        TotalSizeText.Text    = FormatBytes(_metadata.TotalSize);
        FileCountText.Text    = _metadata.Files.Count.ToString();
        PieceCountText.Text   = _metadata.PieceCount.ToString();
        TrackerCountText.Text = _metadata.Trackers.Count.ToString();

        // Extra info
        PieceSizeText.Text = FormatBytes(_metadata.PieceLength);
        CommentText.Text   = string.IsNullOrWhiteSpace(_metadata.Comment) ? "—" : _metadata.Comment;
        CreatedByText.Text = string.IsNullOrWhiteSpace(_metadata.CreatedBy) ? "—" : _metadata.CreatedBy;
        CreatedDateText.Text = _metadata.CreationDate?.ToString("yyyy-MM-dd HH:mm") ?? "—";

        // Private badge
        if (_metadata.IsPrivate)
            PrivateBadge.Visibility = Visibility.Visible;

        // Files list
        var fileItems = new List<FileDisplayItem>();
        for (int i = 0; i < _metadata.Files.Count; i++)
        {
            var f = _metadata.Files[i];
            fileItems.Add(new FileDisplayItem
            {
                Index        = i + 1,
                Path         = f.Path,
                FileName     = System.IO.Path.GetFileName(f.Path),
                Size         = f.Length,
                SizeFormatted = FormatBytes(f.Length)
            });
        }
        FilesListView.ItemsSource = fileItems;

        FileSummaryText.Text = $"{_metadata.Files.Count} file(s)  ·  {FormatBytes(_metadata.TotalSize)} total";

        // Save path
        SavePathText.Text = _savePath;
    }

    // ═══════════════════════════════════════════════════════
    //  EVENT HANDLERS
    // ═══════════════════════════════════════════════════════

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
            DragMove();
    }

    private void BrowseButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            // Determine initial path
            string initialPath;
            try
            {
                initialPath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
                if (!Directory.Exists(initialPath))
                    initialPath = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            }
            catch
            {
                initialPath = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            }

            var dialog = new System.Windows.Forms.FolderBrowserDialog
            {
                Description        = $"Choose where to save: {_metadata.Name}",
                ShowNewFolderButton = true,
                SelectedPath       = initialPath
            };

            if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
            {
                _savePath = dialog.SelectedPath;
                SavePathText.Text = _savePath;
            }
        }
        catch (Exception ex)
        {
            ErrorLogger.LogException(ex, "[TorrentPreviewWindow] BrowseButton_Click");
            MessageBox.Show($"Failed to open folder browser:\n{ex.Message}",
                "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void AddButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_savePath))
        {
            MessageBox.Show("Please select a save location first.",
                "No Location", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        Confirmed = true;
        DialogResult = true;
        Close();
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        Confirmed = false;
        DialogResult = false;
        Close();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        Confirmed = false;
        DialogResult = false;
        Close();
    }

    // ═══════════════════════════════════════════════════════
    //  HELPERS
    // ═══════════════════════════════════════════════════════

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

    /// <summary>
    /// Simple display model for the files list.
    /// </summary>
    public class FileDisplayItem
    {
        public int    Index         { get; set; }
        public string Path          { get; set; } = string.Empty;
        public string FileName      { get; set; } = string.Empty;
        public long   Size          { get; set; }
        public string SizeFormatted { get; set; } = string.Empty;
    }
}
