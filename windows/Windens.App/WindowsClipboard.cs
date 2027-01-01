using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Windens.Core;
using Windens.Input;
using Clipboard = System.Windows.Clipboard;
using DataFormats = System.Windows.DataFormats;
using DataObject = System.Windows.DataObject;
using IDataObject = System.Windows.IDataObject;

namespace Windens.App;

/// <summary>Windows のクリップボードを監視し、読み書きする。UI スレッドで作成すること。</summary>
internal sealed class WindowsClipboard : IClipboardBridge, IDisposable
{
    private const int WmClipboardUpdate = 0x031D;
    private const string PngFormat = "PNG";

    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly HwndSource _window;
    private readonly FileClipboard _files = new();
    private uint _ownSequence;
    private uint _offeredSequence;
    private ClipboardContent? _last;

    public event Action<ClipboardContent>? Changed;
    public event Action<IReadOnlyList<string>>? FilesCopied;

    public WindowsClipboard()
    {
        _window = new HwndSource(new HwndSourceParameters("Windens clipboard") { ParentWindow = -3, WindowStyle = 0 }); // HWND_MESSAGE
        _window.AddHook(OnMessage);
        Native.AddClipboardFormatListener(_window.Handle);
    }

    public void Dispose()
    {
        Native.RemoveClipboardFormatListener(_window.Handle);
        _window.Dispose();
        _files.Dispose();
    }

    public void SetFiles(RemoteFiles files) => _dispatcher.BeginInvoke(async () =>
    {
        try
        {
            await _files.SetAsync(files);
            _ownSequence = Native.GetClipboardSequenceNumber();
            _last = null; // 前と同じ内容がコピーされても送る
        }
        catch (Exception e) when (IsExpected(e)) { }
    });

    public void ClearFiles() => _files.Clear();

    public void Set(ClipboardContent content) => _dispatcher.BeginInvoke(async () =>
    {
        try
        {
            var data = new DataObject();
            if (content.Kind == ClipboardKind.Text)
            {
                data.SetText(Encoding.UTF8.GetString(content.Data).ReplaceLineEndings("\r\n"));
            }
            else
            {
                data.SetImage(BitmapFrame.Create(new MemoryStream(content.Data), BitmapCreateOptions.None, BitmapCacheOption.OnLoad));
                data.SetData(PngFormat, new MemoryStream(content.Data), false); // 透過を保てるアプリ用
            }
            await RetryAsync(() => { Clipboard.SetDataObject(data, true); return true; });
            _ownSequence = Native.GetClipboardSequenceNumber();
            _last = content;
        }
        catch (Exception e) when (IsExpected(e)) { }
    });

    private nint OnMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == WmClipboardUpdate) _dispatcher.BeginInvoke(ReadAsync, DispatcherPriority.Background);
        return 0;
    }

    private async Task ReadAsync()
    {
        if (Changed is null || Native.GetClipboardSequenceNumber() == _ownSequence) return;
        try
        {
            if (await RetryAsync(ReadFiles) is { } files)
            {
                var sequence = Native.GetClipboardSequenceNumber();
                if (sequence == _offeredSequence) return; // 1 度のコピーで通知が続くことがある
                _offeredSequence = sequence;
                _last = null; // この後、前と同じ内容がコピーされても送る
                FilesCopied?.Invoke(files);
                return;
            }
            if (await RetryAsync(Read) is not { IsSendable: true } content) return;
            // クリップボード管理ソフトなどが同じ内容を書き直しても、送り返さない
            if (_last is { } last && last.Kind == content.Kind && last.Data.AsSpan().SequenceEqual(content.Data)) return;
            _last = content;
            Changed?.Invoke(content);
        }
        catch (Exception e) when (IsExpected(e)) { }
    }

    private static IReadOnlyList<string>? ReadFiles() =>
        Clipboard.GetDataObject() is { } data && !IsPrivate(data) && data.GetDataPresent(DataFormats.FileDrop)
            && data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } paths ? paths : null;

    private static ClipboardContent? Read()
    {
        if (Clipboard.GetDataObject() is not { } data || IsPrivate(data) 
            || data.GetDataPresent(DataFormats.FileDrop) || data.GetDataPresent("FileGroupDescriptorW")) return null;
        if (data.GetDataPresent(DataFormats.UnicodeText) && data.GetData(DataFormats.UnicodeText) is string { Length: > 0 } text)
            return new ClipboardContent(ClipboardKind.Text, Encoding.UTF8.GetBytes(text.ReplaceLineEndings("\n")));
        if (data.GetDataPresent(PngFormat) && data.GetData(PngFormat) is MemoryStream png)
            return new ClipboardContent(ClipboardKind.Png, png.ToArray());
        if (!Clipboard.ContainsImage() || Clipboard.GetImage() is not { } image) return null;
        // 透過情報が壊れていて全体が透明になる画像が多いので、不透明として扱う
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(new FormatConvertedBitmap(image, PixelFormats.Bgr32, null, 0)));
        using var output = new MemoryStream();
        encoder.Save(output);
        return new ClipboardContent(ClipboardKind.Png, output.ToArray());
    }

    /// <summary>パスワード管理ソフトなどが、記録しないよう印を付けた内容か。</summary>
    private static bool IsPrivate(IDataObject data)
    {
        if (data.GetDataPresent("ExcludeClipboardContentFromMonitorProcessing")) return true;
        return data.GetDataPresent("CanIncludeInClipboardHistory")
            && data.GetData("CanIncludeInClipboardHistory") is MemoryStream { Length: >= 4 } flag
            && BitConverter.ToInt32(flag.ToArray()) == 0;
    }

    /// <summary>他のアプリがクリップボードを開いていると失敗するので、少し待ってやり直す。</summary>
    private static async Task<T> RetryAsync<T>(Func<T> action)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return action(); }
            catch (ExternalException) when (attempt < 3) { await Task.Delay(50); }
        }
    }

    private static bool IsExpected(Exception e) =>
        e is ExternalException or NotSupportedException or FormatException or IOException or ArgumentException
            or InvalidOperationException or OverflowException or OutOfMemoryException;
}
