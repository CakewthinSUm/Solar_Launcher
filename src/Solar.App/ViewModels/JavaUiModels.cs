using CommunityToolkit.Mvvm.Input;
using Solar.Core.Java;

namespace Solar.App.ViewModels;

/// <summary>Java 选择下拉框选项（全局设置与单版本设置共用）。</summary>
public sealed record JavaChoiceItem(string Value, string Label, string Detail)
{
    public override string ToString() => Label;
}

/// <summary>设置页已检测/导入/托管的 Java 运行时条目。</summary>
public sealed class JavaRuntimeItem
{
    public JavaRuntimeItem(
        JavaRuntime runtime,
        Action<JavaRuntimeItem> openFolder,
        Func<JavaRuntimeItem, Task> removeAsync,
        Func<JavaRuntimeItem, Task> deleteAsync)
    {
        Runtime = runtime;
        Title = $"Java {runtime.MajorVersion} ({runtime.Version})";
        Subtitle = string.IsNullOrWhiteSpace(runtime.Vendor)
            ? $"{runtime.ArchitectureLabel} · {runtime.KindLabel}"
            : $"{runtime.ArchitectureLabel} · {runtime.KindLabel} · {runtime.Vendor}";
        SourceBadge = runtime.Source switch
        {
            JavaSource.Managed => "启动器下载",
            JavaSource.Manual => "手动导入",
            _ => "自动检测",
        };
        OpenFolderCommand = new RelayCommand(() => openFolder(this));
        RemoveCommand = new AsyncRelayCommand(() => removeAsync(this));
        DeleteCommand = new AsyncRelayCommand(() => deleteAsync(this));
    }

    public JavaRuntime Runtime { get; }

    public string Title { get; }

    public string Subtitle { get; }

    public string Path => Runtime.Path;

    public string SourceBadge { get; }

    public bool Is32Bit => !Runtime.Is64Bit;

    public bool CanRemove => Runtime.Source == JavaSource.Manual;

    public bool CanDelete => Runtime.Source == JavaSource.Managed;

    public IRelayCommand OpenFolderCommand { get; }

    public IAsyncRelayCommand RemoveCommand { get; }

    public IAsyncRelayCommand DeleteCommand { get; }
}
