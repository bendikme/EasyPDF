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
    private bool HasPendingEdits => _saving || _inlineText != null || View.HasUnsavedEdits;

    private bool CanLeaveDocument()
    {
        FinishTextEdit(true);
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
        if (!_document.CanAnnotate && !_document.CanModify)
        {
            ShowNotice(Strings.Edit_Mode, Strings.Edit_Protected);
            return;
        }
        CloseModel();
        if (!_document.CanModify) _lastTool = EditTool.Pen;
        if (!_document.CanAnnotate) _lastTool = EditTool.Type;
        View.SetTool(View.Tool is null ? _lastTool : null);
        UpdateEditBar();
        View.Focus();
    }

    private void OnToolClick(object sender, RoutedEventArgs e)
    {
        _lastTool = sender == TypeButton ? EditTool.Type : sender == SelectButton ? EditTool.Select :
            sender == LineButton ? EditTool.Line : sender == BoxButton ? EditTool.Box :
            sender == OvalButton ? EditTool.Oval : sender == PathButton ? EditTool.Path :
            sender == TextButton ? EditTool.Text : sender == HighlightButton ? EditTool.Highlight : EditTool.Pen;
        View.SetTool(_lastTool);
        UpdateEditBar();
        View.Focus();
    }

    private void UpdateEditBar()
    {
        EditBar.Visibility = View.Tool is null ? Visibility.Collapsed : Visibility.Visible;
        EditButton.Tag = View.Tool is null ? null : "on";
        if (View.Tool != null)
        {
            ObjectTools.Visibility = _document?.CanModify == true ? Visibility.Visible : Visibility.Collapsed;
            PenButton.IsEnabled = HighlightButton.IsEnabled = TextButton.IsEnabled = _document?.CanAnnotate == true;
            SelectButton.Tag = View.Tool == EditTool.Select ? "on" : null;
            TypeButton.Tag = View.Tool == EditTool.Type ? "on" : null;
            LineButton.Tag = View.Tool == EditTool.Line ? "on" : null;
            BoxButton.Tag = View.Tool == EditTool.Box ? "on" : null;
            OvalButton.Tag = View.Tool == EditTool.Oval ? "on" : null;
            PathButton.Tag = View.Tool == EditTool.Path ? "on" : null;
            DeleteButton.IsEnabled = View.SelectedObject != null;
            ColourButton.Visibility = WeightButton.Visibility = View.SelectedObject != null ||
                View.Tool is EditTool.Type or EditTool.Line or EditTool.Box or EditTool.Oval or EditTool.Path
                ? Visibility.Visible : Visibility.Collapsed;
            ColourButton.IsEnabled = WeightButton.IsEnabled = _inlineText == null;
            var isText = View.Tool == EditTool.Type || View.SelectedObject?.Text != null;
            InkSample.Fill = new System.Windows.Media.SolidColorBrush(_editingRun?.Color ?? View.SelectedObject?.Color ?? View.DrawingInk);
            WeightButton.Content = $"{_editingRun?.Em ?? ToolWeight(isText):0.##} pt";
            SelectButton.ToolTip = View.SelectedObject == null ? Strings.Edit_SelectTip : Strings.Edit_ObjectHelp;
            WeightButton.ToolTip = isText ? Strings.Edit_Size : Strings.Edit_Weight;
        }
        PenButton.Tag = View.Tool == EditTool.Pen ? "on" : null;
        HighlightButton.Tag = View.Tool == EditTool.Highlight ? "on" : null;
        TextButton.Tag = View.Tool == EditTool.Text ? "on" : null;
        UndoButton.IsEnabled = View.CanUndo;
        RedoButton.IsEnabled = View.CanRedo;
        SaveCopyButton.IsEnabled = !_saving && (_inlineText != null || View.CanUndo || View.HasUnsavedEdits);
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
        FinishTextEdit(true);
        if (_document is not { } document || !SaveCopyButton.IsEnabled) return;
        try
        {
            if (View.ApplyingContent && !await View.ContentUpdate) return;
            if (_document != document || _inlineText != null) return;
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
        FinishTextEdit(true);
        if (_document is not { } document || _saving) return;
        if (_inlineText != null || (View.ApplyingContent && !await View.ContentUpdate))
            throw new IOException(Strings.Edit_ObjectFailed);
        if (_document != document || _saving) return;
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
