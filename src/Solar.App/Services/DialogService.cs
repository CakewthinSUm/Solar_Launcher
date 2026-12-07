using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Solar.App.Services;

/// <summary>「保存 / 不保存 / 取消」对话框的结果。</summary>
public enum SaveChangesChoice
{
    /// <summary>保存后再继续。</summary>
    Save,

    /// <summary>放弃修改继续。</summary>
    Discard,

    /// <summary>取消，留在原处。</summary>
    Cancel,
}

public interface IDialogService
{
    Task ShowMessageAsync(string title, string message);
    Task<bool> ShowConfirmAsync(string title, string message, string primaryText = "确定", string closeText = "取消");

    /// <summary>询问未保存的修改怎么处理。</summary>
    Task<SaveChangesChoice> ShowSaveChangesAsync(string title, string message);

    /// <summary>单行文本输入框；用户取消时返回 null。</summary>
    Task<string?> ShowInputAsync(string title, string message, string initialValue = "");

    /// <summary>
    /// 带一个勾选框的确认框。返回 (是否确认, 是否勾选)；
    /// 用户关掉对话框时返回 (false, false)。
    /// </summary>
    Task<(bool Confirmed, bool Checked)> ShowConfirmWithCheckBoxAsync(
        string title,
        string message,
        string checkBoxText,
        string primaryText = "确定",
        string closeText = "取消",
        bool defaultChecked = false);

    /// <summary>通过全局对话框互斥锁展示自定义 ContentDialog，避免并发弹出崩溃。</summary>
    Task<ContentDialogResult> ShowCustomAsync(ContentDialog dialog);
}

public sealed class DialogService : IDialogService
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task ShowMessageAsync(string title, string message)
    {
        var dialog = CreateDialog(title, message, "确定");
        await ShowAsync(dialog);
    }

    public async Task<bool> ShowConfirmAsync(string title, string message, string primaryText = "确定", string closeText = "取消")
    {
        var dialog = CreateDialog(title, message, primaryText, closeText);
        return await ShowAsync(dialog) == ContentDialogResult.Primary;
    }

    public async Task<SaveChangesChoice> ShowSaveChangesAsync(string title, string message)
    {
        var dialog = CreateDialog(title, message, "保存", "取消");
        dialog.SecondaryButtonText = "不保存";

        return await ShowAsync(dialog) switch
        {
            ContentDialogResult.Primary => SaveChangesChoice.Save,
            ContentDialogResult.Secondary => SaveChangesChoice.Discard,
            _ => SaveChangesChoice.Cancel,
        };
    }

    public async Task<string?> ShowInputAsync(string title, string message, string initialValue = "")
    {
        var input = new TextBox
        {
            Text = initialValue,
            SelectionStart = initialValue.Length,
            Margin = new Thickness(0, 12, 0, 0),
        };

        var content = new StackPanel();
        content.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
        content.Children.Add(input);

        var dialog = new ContentDialog
        {
            Title = title,
            Content = content,
            PrimaryButtonText = "确定",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = App.MainWindow?.Content?.XamlRoot,
        };

        return await ShowAsync(dialog) == ContentDialogResult.Primary ? input.Text : null;
    }

    public async Task<(bool Confirmed, bool Checked)> ShowConfirmWithCheckBoxAsync(
        string title,
        string message,
        string checkBoxText,
        string primaryText = "确定",
        string closeText = "取消",
        bool defaultChecked = false)
    {
        var checkBox = new CheckBox
        {
            Content = checkBoxText,
            IsChecked = defaultChecked,
            Margin = new Thickness(0, 12, 0, 0),
        };

        var content = new StackPanel();
        content.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
        content.Children.Add(checkBox);

        var dialog = new ContentDialog
        {
            Title = title,
            Content = content,
            PrimaryButtonText = primaryText,
            CloseButtonText = closeText,
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = App.MainWindow?.Content?.XamlRoot,
        };

        var result = await ShowAsync(dialog);
        return (result == ContentDialogResult.Primary, checkBox.IsChecked == true);
    }

    public Task<ContentDialogResult> ShowCustomAsync(ContentDialog dialog) => ShowAsync(dialog);

    private static ContentDialog CreateDialog(string title, string message, string primaryText, string? closeText = null) => new()
    {
        Title = title,
        Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
        PrimaryButtonText = primaryText,
        CloseButtonText = closeText,
        DefaultButton = ContentDialogButton.Primary,
        XamlRoot = App.MainWindow?.Content?.XamlRoot,
    };

    private async Task<ContentDialogResult> ShowAsync(ContentDialog dialog)
    {
        await _gate.WaitAsync();
        try
        {
            dialog.XamlRoot ??= App.MainWindow?.Content?.XamlRoot;
            if (dialog.XamlRoot is null)
            {
                return ContentDialogResult.None;
            }

            return await dialog.ShowAsync();
        }
        catch (Exception ex) when (ex is InvalidOperationException
                                       or ArgumentException
                                       or System.Runtime.InteropServices.COMException)
        {
            // 若页面直接弹了独立 ContentDialog 导致并发冲突，或窗口正在关闭，安全返回 None
            return ContentDialogResult.None;
        }
        finally
        {
            _gate.Release();
        }
    }
}
