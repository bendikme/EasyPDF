using System.IO;
using System.Windows;
using EasyPDF.Pdf;
using EasyPDF.Resources;
using EasyPDF.Services;
using Microsoft.Win32;

namespace EasyPDF.Views;

public partial class MainWindow
{
    private bool _saving;
    private EditTool _lastTool = EditTool.Pen;
    private bool HasPendingEdits => _saving || View.HasUnsavedEdits;

    private bool CanLeaveDocument()
    {
        if (_saving)
        {
            ShowToast(Strings.Edit_Saving);
            return false;
        }
        return !View.HasUnsavedEdits || Confirm(Strings.Edit_DiscardTitle, Strings.Edit_DiscardMessage,
            _document!.FileName, Strings.Edit_Discard);
    }

    private void OnEditClick(object sender, RoutedEventArgs e) => ToggleEditing();

    private void ToggleEditing()
    {
        if (_document is null) return;
        if (!_document.CanAnnotate)
        {
            ShowNotice(Strings.Edit_Mode, Strings.Edit_Protected);
            return;
        }
        CloseModel();
        View.SetTool(View.Tool is null ? _lastTool : null);
        UpdateEditBar();
        View.Focus();
    }

    private void OnToolClick(object sender, RoutedEventArgs e)
    {
        _lastTool = sender == TextButton ? EditTool.Text : sender == HighlightButton ? EditTool.Highlight : EditTool.Pen;
        View.SetTool(_lastTool);
        UpdateEditBar();
        View.Focus();
    }

    private void UpdateEditBar()
    {
        EditBar.Visibility = View.Tool is null ? Visibility.Collapsed : Visibility.Visible;
        EditButton.Tag = View.Tool is null ? null : "on";
        PenButton.Tag = View.Tool == EditTool.Pen ? "on" : null;
        HighlightButton.Tag = View.Tool == EditTool.Highlight ? "on" : null;
        TextButton.Tag = View.Tool == EditTool.Text ? "on" : null;
        UndoButton.IsEnabled = View.CanUndo;
        RedoButton.IsEnabled = View.CanRedo;
        SaveCopyButton.IsEnabled = !_saving && (View.CanUndo || View.HasUnsavedEdits);
        SaveCopyButton.Content = _saving ? Strings.Edit_Saving : Strings.Edit_Save;
        if (_document is not { } document) return;
        var name = (View.HasUnsavedEdits ? "* " : "") + document.FileName;
        Title = $"{name} - {AppIdentity.Name}";
        BrandTitle.Text = name;
    }

    private void OnUndoClick(object sender, RoutedEventArgs e) => View.UndoEdit();
    private void OnRedoClick(object sender, RoutedEventArgs e) => View.RedoEdit();
    private void OnSaveCopyClick(object sender, RoutedEventArgs e) => SaveCopy();

    private async void SaveCopy()
    {
        if (_document is not { } document || !SaveCopyButton.IsEnabled) return;
        try
        {
            var dialog = new SaveFileDialog
            {
                Title = Strings.Edit_Save,
                FileName = $"{Path.GetFileNameWithoutExtension(document.FileName)} - {Strings.Edit_Suffix}.pdf",
                InitialDirectory = Path.GetDirectoryName(document.FilePath),
                DefaultExt = ".pdf",
                Filter = $"{Strings.Open_Filter_Pdf}|*.pdf",
                OverwritePrompt = true,
            };
            if (dialog.ShowDialog(this) != true || _document != document) return;
            await SaveCopyAsync(dialog.FileName);
            ShowToast(UiLanguage.Format(Strings.Edit_Saved, Path.GetFileName(dialog.FileName)));
        }
        catch (Exception ex)
        {
            AppLog.Warn("Saving an edited copy failed.", ex);
            ShowNotice(Strings.Edit_Failed, ex.Message);
        }
    }

    internal async Task SaveCopyAsync(string path)
    {
        if (_document is not { } document || _saving) return;
        var snapshot = View.SnapshotEdits();
        _saving = true;
        UpdateEditBar();
        try
        {
            await document.SaveEditsAsync(path, snapshot);
            View.MarkSaved(snapshot);
        }
        finally
        {
            _saving = false;
            UpdateEditBar();
        }
    }
}
