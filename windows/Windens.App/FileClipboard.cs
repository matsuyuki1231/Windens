using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text.Json;
using System.Windows.Threading;
using Windens.Core;
using IDataObject = System.Runtime.InteropServices.ComTypes.IDataObject;

namespace Windens.App;

/// <summary>
/// Mac でコピーされたファイルを、エクスプローラーで貼り付けられるようにする。
/// 貼り付けの間はネットワークを待つので、画面を止めないよう専用のスレッドで応じる。
/// </summary>
internal sealed class FileClipboard : IDisposable
{
    private readonly Thread _thread;
    private readonly Dispatcher _dispatcher;
    private FileDataObject? _current;

    public FileClipboard()
    {
        var ready = new TaskCompletionSource<Dispatcher>();
        _thread = new Thread(() =>
        {
            OleNative.OleInitialize(0);
            ready.SetResult(Dispatcher.CurrentDispatcher);
            Dispatcher.Run();
        }) { IsBackground = true, Name = "Windens files" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _dispatcher = ready.Task.Result;
    }

    public Task SetAsync(RemoteFiles files) => _dispatcher.InvokeAsync(() =>
    {
        var data = new FileDataObject(files);
        for (var attempt = 0; ; attempt++)
        {
            var result = OleNative.OleSetClipboard(data);
            if (result >= 0) break;
            // 他のアプリがクリップボードを開いていると失敗するので、少し待ってやり直す
            if (attempt == 3) Marshal.ThrowExceptionForHR(result);
            Thread.Sleep(50);
        }
        _current = data;
    }).Task;

    /// <summary>もう貼り付けられないので取り下げる。他のものがコピーされていれば何もしない。</summary>
    public void Clear() => _dispatcher.BeginInvoke(Withdraw);

    public void Dispose()
    {
        _dispatcher.BeginInvoke(() => { Withdraw(); _dispatcher.InvokeShutdown(); });
        _thread.Join(TimeSpan.FromSeconds(1));
    }

    private void Withdraw()
    {
        if (_current is { } data && OleNative.OleIsCurrentClipboard(data) == 0) OleNative.OleSetClipboard(null);
        _current = null;
    }
}

/// <summary>これがあると、エクスプローラーは裏でコピーし、その間も操作できる。</summary>
[ComImport, Guid("3D8B0590-F691-11D2-8EA9-006097DF5BD4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IDataObjectAsyncCapability
{
    void SetAsyncMode([MarshalAs(UnmanagedType.Bool)] bool async);
    void GetAsyncMode([MarshalAs(UnmanagedType.Bool)] out bool async);
    void StartOperation(IBindCtx? reserved);
    void InOperation([MarshalAs(UnmanagedType.Bool)] out bool inProgress);
    void EndOperation(int result, IBindCtx? reserved, uint effects);
}

[ComVisible(true)]
internal sealed class FileDataObject(RemoteFiles files) : IDataObject, IDataObjectAsyncCapability
{
    private static readonly short Descriptor = OleNative.Format("FileGroupDescriptorW");
    private static readonly short Contents = OleNative.Format("FileContents");
    private static readonly short DropEffect = OleNative.Format("Preferred DropEffect");

    private static readonly FORMATETC[] Formats =
        [Make(Descriptor, TYMED.TYMED_HGLOBAL), Make(Contents, TYMED.TYMED_ISTREAM), Make(DropEffect, TYMED.TYMED_HGLOBAL)];

    private bool _busy;

    public int QueryGetData(ref FORMATETC format)
    {
        foreach (var f in Formats)
            if (f.cfFormat == format.cfFormat && (f.tymed & format.tymed) != 0 && format.dwAspect == DVASPECT.DVASPECT_CONTENT) return 0;
        return OleNative.BadFormat;
    }

    public void GetData(ref FORMATETC format, out STGMEDIUM medium)
    {
        medium = default;
        Marshal.ThrowExceptionForHR(QueryGetData(ref format));
        if (format.cfFormat == DropEffect)
        {
            medium = Global(BitConverter.GetBytes(1)); // 移動ではなくコピー
            return;
        }
        var list = OleNative.Wait(files.ListAsync());
        if (format.cfFormat == Descriptor)
        {
            medium = Global(FileGroupDescriptor.Build(list));
            return;
        }
        var index = format.lindex;
        if (index < 0 || index >= list.Count || list[index].IsDirectory) throw new COMException(null, OleNative.BadIndex);
        medium.tymed = TYMED.TYMED_ISTREAM;
        medium.unionmember = Marshal.GetComInterfaceForObject<RemoteFileStream, IStream>(
            new RemoteFileStream(list[index], files.OpenRead(index, list[index].Size)));
    }

    public IEnumFORMATETC EnumFormatEtc(DATADIR direction)
    {
        if (direction != DATADIR.DATADIR_GET) throw new NotImplementedException();
        Marshal.ThrowExceptionForHR(OleNative.SHCreateStdEnumFmtEtc((uint)Formats.Length, Formats, out var result));
        return result;
    }

    public int GetCanonicalFormatEtc(ref FORMATETC formatIn, out FORMATETC formatOut)
    {
        formatOut = formatIn;
        formatOut.ptd = 0;
        return 0x00040130; // DATA_S_SAMEFORMATETC
    }

    public void GetDataHere(ref FORMATETC format, ref STGMEDIUM medium) => throw new NotImplementedException();
    public void SetData(ref FORMATETC formatIn, ref STGMEDIUM medium, bool release) => throw new NotImplementedException();
    public int DAdvise(ref FORMATETC format, ADVF advf, IAdviseSink adviseSink, out int connection)
    {
        connection = 0;
        return OleNative.AdviseNotSupported;
    }
    public void DUnadvise(int connection) => throw new COMException(null, OleNative.AdviseNotSupported);
    public int EnumDAdvise(out IEnumSTATDATA? enumAdvise)
    {
        enumAdvise = null;
        return OleNative.AdviseNotSupported;
    }

    public void SetAsyncMode(bool async) { }
    public void GetAsyncMode(out bool async) => async = true;
    public void StartOperation(IBindCtx? reserved) => _busy = true;
    public void InOperation(out bool inProgress) => inProgress = _busy;
    public void EndOperation(int result, IBindCtx? reserved, uint effects) => _busy = false;

    private static FORMATETC Make(short format, TYMED tymed) =>
        new() { cfFormat = format, dwAspect = DVASPECT.DVASPECT_CONTENT, lindex = -1, tymed = tymed };

    private static STGMEDIUM Global(byte[] data)
    {
        var handle = OleNative.GlobalAlloc(0x2, (nuint)data.Length); // GMEM_MOVEABLE
        if (handle == 0) throw new OutOfMemoryException();
        Marshal.Copy(data, 0, OleNative.GlobalLock(handle), data.Length);
        OleNative.GlobalUnlock(handle);
        return new STGMEDIUM { tymed = TYMED.TYMED_HGLOBAL, unionmember = handle };
    }
}

[ComVisible(true)]
internal sealed class RemoteFileStream(RemoteFile file, RemoteFileReader reader) : IStream
{
    private long _position;

    public void Read(byte[] buffer, int count, nint read)
    {
        var total = OleNative.Wait(reader.ReadAsync(_position, buffer.AsMemory(0, count)));
        _position += total;
        if (read != 0) Marshal.WriteInt32(read, total);
    }

    public void Seek(long move, int origin, nint position)
    {
        var target = move + origin switch { 0 => 0, 1 => _position, 2 => file.Size, _ => throw new ArgumentException(null, nameof(origin)) };
        if (target < 0) throw new COMException(null, OleNative.InvalidFunction);
        _position = target;
        if (position != 0) Marshal.WriteInt64(position, target);
    }

    public void Stat(out STATSTG stat, int flags) =>
        stat = new STATSTG { type = 2, cbSize = file.Size, pwcsName = (flags & 1) != 0 ? null! : Path.GetFileName(file.Path) };

    public void CopyTo(IStream target, long count, nint read, nint written)
    {
        var buffer = new byte[RemoteFileReader.BlockSize];
        long total = 0;
        while (total < count)
        {
            var n = OleNative.Wait(reader.ReadAsync(_position, buffer.AsMemory(0, (int)Math.Min(buffer.Length, count - total))));
            if (n == 0) break;
            target.Write(buffer, n, 0);
            _position += n;
            total += n;
        }
        if (read != 0) Marshal.WriteInt64(read, total);
        if (written != 0) Marshal.WriteInt64(written, total);
    }

    public void Write(byte[] buffer, int count, nint written) => throw new COMException(null, OleNative.AccessDenied);
    public void SetSize(long size) => throw new COMException(null, OleNative.AccessDenied);
    public void Commit(int flags) { }
    public void Revert() { }
    public void LockRegion(long offset, long count, int type) => throw new COMException(null, OleNative.InvalidFunction);
    public void UnlockRegion(long offset, long count, int type) => throw new COMException(null, OleNative.InvalidFunction);
    public void Clone(out IStream stream) => throw new NotImplementedException();
}

internal static class OleNative
{
    public const int BadFormat = unchecked((int)0x80040064), BadIndex = unchecked((int)0x80040068),
        AdviseNotSupported = unchecked((int)0x80040003), ReadFault = unchecked((int)0x8003001E),
        InvalidFunction = unchecked((int)0x80030001), AccessDenied = unchecked((int)0x80030005);

    /// <summary>取り寄せに失敗したら、エクスプローラーに読み取りの失敗として伝える。</summary>
    public static T Wait<T>(Task<T> task)
    {
        try { return task.GetAwaiter().GetResult(); }
        catch (Exception e) when (e is IOException or InvalidDataException or JsonException or System.TimeoutException
            or OperationCanceledException or ObjectDisposedException)
        {
            throw new COMException(e.Message, ReadFault);
        }
    }

    public static short Format(string name)
    {
        var id = RegisterClipboardFormat(name);
        return id != 0 ? unchecked((short)id) : throw new Win32Exception();
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "RegisterClipboardFormatW")]
    private static extern uint RegisterClipboardFormat(string name);

    [DllImport("ole32.dll")]
    public static extern int OleInitialize(nint reserved);

    [DllImport("ole32.dll")]
    public static extern int OleSetClipboard(IDataObject? data);

    [DllImport("ole32.dll")]
    public static extern int OleIsCurrentClipboard(IDataObject data);

    [DllImport("shell32.dll")]
    public static extern int SHCreateStdEnumFmtEtc(uint count, [In] FORMATETC[] formats, out IEnumFORMATETC result);

    [DllImport("kernel32.dll")]
    public static extern nint GlobalAlloc(uint flags, nuint size);

    [DllImport("kernel32.dll")]
    public static extern nint GlobalLock(nint handle);

    [DllImport("kernel32.dll")]
    public static extern bool GlobalUnlock(nint handle);
}
