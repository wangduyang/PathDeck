using System.IO;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Microsoft.VisualBasic.FileIO;

namespace QuickFileDesk;

internal sealed record OperationResult(int Completed, string[] Remaining, string[] Errors, Dictionary<string, string>? Moves = null, bool Canceled = false);

internal sealed record BatchDeleteRequest(
    string[] Paths,
    IntPtr OwnerWindow,
    uint OperationFlags,
    Action<int> ReportCurrentItem);

internal sealed record BatchDeleteOutcome(
    int[] CompletedIndices,
    Dictionary<int, string> Errors,
    bool Canceled);

internal static class FileOperations
{
    internal const uint FofNoConfirmation = 0x00000010;
    internal const uint FofAllowUndo = 0x00000040;
    internal const uint FofWantNukeWarning = 0x00004000;
    internal const uint FofxRecycleOnDelete = 0x00080000;
    internal const uint FofxAddUndoRecord = 0x20000000;
    internal const uint ShellRecycleFlags =
        FofAllowUndo | FofWantNukeWarning | FofxRecycleOnDelete | FofxAddUndoRecord;

    private const uint SigdnFileSysPath = 0x80058000;
    private const int CopyEngineUserIgnored = 0x00270005;
    private const int CopyEngineUserCancelled = unchecked((int)0x80270000);
    private const int ErrorCancelled = unchecked((int)0x800704C7);
    private const int ErrorFileNotFound = unchecked((int)0x80070002);
    private const int FailHResult = unchecked((int)0x80004005);
    private static readonly Guid ClsidFileOperation = new("3ad05575-8857-4850-9277-11b85bdb8e09");

    public static OperationResult Paste(string[] paths, string destination, bool move)
    {
        destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        if (!Directory.Exists(destination))
            throw new DirectoryNotFoundException("目标文件夹无法访问。");

        var moves = move ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) : null;
        var completed = 0;
        var remaining = new List<string>();
        var errors = new List<string>();
        foreach (var path in paths)
        {
            try
            {
                if (!Path.IsPathFullyQualified(path))
                    throw new IOException("剪贴板中有无效的文件路径。");

                var source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
                var name = Path.GetFileName(source);
                if (name.Length == 0)
                    throw new IOException("请选择驱动器内的文件或文件夹。");

                var isDirectory = (File.GetAttributes(source) & FileAttributes.Directory) != 0;
                if (isDirectory && (SamePath(source, destination) ||
                    destination.StartsWith(source + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
                    throw new IOException("不能将文件夹复制或移动到它自己里面。");

                var target = Path.Combine(destination, name);
                if (move && SamePath(source, target))
                {
                    remaining.Add(path);
                    continue;
                }

                target = AvailableName(destination, name, isDirectory);
                if (isDirectory)
                {
                    if (move)
                        FileSystem.MoveDirectory(source, target, UIOption.AllDialogs, UICancelOption.ThrowException);
                    else
                        FileSystem.CopyDirectory(source, target, UIOption.AllDialogs, UICancelOption.ThrowException);
                }
                else if (move)
                    File.Move(source, target);
                else
                    File.Copy(source, target);
                if (moves is not null) moves[source] = target;

                completed++;
            }
            catch (OperationCanceledException)
            {
                remaining.AddRange(paths.Skip(completed + remaining.Count));
                break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                remaining.Add(path);
                errors.Add($"{Path.GetFileName(path)} · {ex.Message}");
            }
        }
        return new(completed, remaining.ToArray(), errors.ToArray(), moves);
    }

    public static OperationResult Recycle(string[] paths, Action<int> reportCurrentItem) =>
        Recycle(paths, IntPtr.Zero, reportCurrentItem, DeleteBatchWithShell);

    public static OperationResult Recycle(string[] paths, IntPtr ownerWindow, Action<int> reportCurrentItem) =>
        Recycle(paths, ownerWindow, reportCurrentItem, DeleteBatchWithShell);

    internal static OperationResult Recycle(
        string[] paths,
        IntPtr ownerWindow,
        Action<int> reportCurrentItem,
        Func<BatchDeleteRequest, BatchDeleteOutcome> deleteBatch)
    {
        var invalidByOriginal = new Dictionary<int, string>();
        var validPaths = new List<string>(paths.Length);
        var validOriginalIndices = new List<int>(paths.Length);
        var batchIndexByOriginal = new Dictionary<int, int>(paths.Length);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var index = 0; index < paths.Length; index++)
        {
            var path = paths[index];
            if (!TryNormalizeDeletablePath(path, out var normalized))
            {
                invalidByOriginal[index] = $"{Path.GetFileName(path)} · 无法删除该项目。";
                continue;
            }
            if (!seen.Add(normalized)) continue;
            var batchIndex = validPaths.Count;
            validPaths.Add(normalized);
            validOriginalIndices.Add(index);
            batchIndexByOriginal[index] = batchIndex;
        }

        if (validPaths.Count == 0)
        {
            var invalidRemaining = new List<string>(invalidByOriginal.Count);
            var invalidErrors = new List<string>(invalidByOriginal.Count);
            for (var index = 0; index < paths.Length; index++)
            {
                if (!invalidByOriginal.TryGetValue(index, out var error)) continue;
                invalidRemaining.Add(paths[index]);
                invalidErrors.Add(error);
            }
            return new(0, invalidRemaining.ToArray(), invalidErrors.ToArray());
        }

        reportCurrentItem(validOriginalIndices[0]);
        var outcome = deleteBatch(new BatchDeleteRequest(
            validPaths.ToArray(),
            ownerWindow,
            ShellRecycleFlags,
            batchIndex =>
            {
                if (batchIndex >= 0 && batchIndex < validOriginalIndices.Count)
                    reportCurrentItem(validOriginalIndices[batchIndex]);
            }));

        var completedBatchIndices = outcome.CompletedIndices.ToHashSet();
        var remaining = new List<string>();
        var errors = new List<string>();
        var completed = 0;

        for (var index = 0; index < paths.Length; index++)
        {
            if (invalidByOriginal.TryGetValue(index, out var invalidError))
            {
                remaining.Add(paths[index]);
                errors.Add(invalidError);
                continue;
            }
            if (!batchIndexByOriginal.TryGetValue(index, out var batchIndex))
                continue;
            if (completedBatchIndices.Contains(batchIndex))
            {
                completed++;
                continue;
            }
            remaining.Add(paths[index]);
            if (outcome.Errors.TryGetValue(batchIndex, out var batchError))
                errors.Add($"{Path.GetFileName(validPaths[batchIndex])} · {batchError}");
        }

        return new(completed, remaining.ToArray(), errors.ToArray(), Canceled: outcome.Canceled);
    }

    private static bool TryNormalizeDeletablePath(string path, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return false;
        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (Path.GetFileName(full).Length == 0) return false;
            normalized = full;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static BatchDeleteOutcome DeleteBatchWithShell(BatchDeleteRequest request)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
            return ExecuteShellDeleteBatch(request);

        BatchDeleteOutcome? result = null;
        ExceptionDispatchInfo? captured = null;
        var thread = new Thread(() =>
        {
            try { result = ExecuteShellDeleteBatch(request); }
            catch (Exception ex) { captured = ExceptionDispatchInfo.Capture(ex); }
        })
        {
            IsBackground = true,
            Name = "PathDeck.ShellDelete"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        captured?.Throw();
        return result ?? new([], [], false);
    }

    private static BatchDeleteOutcome ExecuteShellDeleteBatch(BatchDeleteRequest request)
    {
        var batchIndices = new List<int>(request.Paths.Length);
        var pidls = new List<IntPtr>(request.Paths.Length);
        var errors = new Dictionary<int, string>();
        var indexByPath = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        object? shellItemArray = null;
        IFileOperation? fileOp = null;
        uint cookie = 0;
        var advised = false;

        try
        {
            for (var i = 0; i < request.Paths.Length; i++)
            {
                var path = request.Paths[i];
                var parseHr = SHParseDisplayName(path, IntPtr.Zero, out var pidl, 0, out _);
                if (parseHr < 0 || pidl == IntPtr.Zero)
                {
                    errors[i] = DescribeHResult(parseHr < 0 ? parseHr : ErrorFileNotFound);
                    continue;
                }
                pidls.Add(pidl);
                batchIndices.Add(i);
                indexByPath[path] = i;
            }

            if (pidls.Count == 0)
                return new([], errors, false);

            var arrayHr = SHCreateShellItemArrayFromIDLists((uint)pidls.Count, pidls.ToArray(), out shellItemArray);
            if (arrayHr < 0 || shellItemArray is null)
            {
                var message = DescribeHResult(arrayHr < 0 ? arrayHr : FailHResult);
                foreach (var index in batchIndices) errors[index] = message;
                return new([], errors, false);
            }

            var comType = Type.GetTypeFromCLSID(ClsidFileOperation, throwOnError: true)!;
            fileOp = (IFileOperation)Activator.CreateInstance(comType)!;

            var sink = new RecycleProgressSink(indexByPath, request.ReportCurrentItem);
            if (fileOp.Advise(sink, out cookie) >= 0) advised = true;
            if (request.OwnerWindow != IntPtr.Zero)
                fileOp.SetOwnerWindow(request.OwnerWindow);

            var flagsHr = fileOp.SetOperationFlags(request.OperationFlags);
            if (flagsHr < 0)
            {
                var message = DescribeHResult(flagsHr);
                foreach (var index in batchIndices) errors[index] = message;
                return new([], errors, false);
            }

            var queueHr = fileOp.DeleteItems(shellItemArray);
            if (queueHr < 0)
            {
                var message = DescribeHResult(queueHr);
                foreach (var index in batchIndices) errors[index] = message;
                return new([], errors, false);
            }

            var performHr = fileOp.PerformOperations();
            var aborted = fileOp.GetAnyOperationsAborted(out var anyAborted) >= 0 && anyAborted;
            var canceled = aborted || IsCancellationHResult(performHr);

            var completed = new List<int>(batchIndices.Count);
            foreach (var index in batchIndices)
            {
                var path = request.Paths[index];
                if (sink.Results.TryGetValue(index, out var itemHr))
                {
                    if (IsCancellationHResult(itemHr))
                    {
                        canceled = true;
                        continue;
                    }
                    if (itemHr == CopyEngineUserIgnored)
                        continue;
                    if (itemHr < 0)
                    {
                        errors[index] = DescribeHResult(itemHr);
                        continue;
                    }
                    if (!Exists(path))
                        completed.Add(index);
                    continue;
                }

                if (!Exists(path))
                    completed.Add(index);
                else if (!canceled && performHr < 0)
                    errors[index] = DescribeHResult(performHr);
            }

            return new(completed.ToArray(), errors, canceled);
        }
        finally
        {
            if (fileOp is not null)
            {
                if (advised)
                {
                    try { fileOp.Unadvise(cookie); } catch { }
                }
                Marshal.FinalReleaseComObject(fileOp);
            }
            if (shellItemArray is not null && Marshal.IsComObject(shellItemArray))
                Marshal.FinalReleaseComObject(shellItemArray);
            foreach (var pidl in pidls)
            {
                if (pidl != IntPtr.Zero) ILFree(pidl);
            }
        }
    }

    private static bool IsCancellationHResult(int hr) => hr == CopyEngineUserCancelled || hr == ErrorCancelled;

    private static string DescribeHResult(int hr) =>
        Marshal.GetExceptionForHR(hr)?.Message ?? $"操作失败（0x{hr:X8}）。";

    private sealed class RecycleProgressSink(Dictionary<string, int> indexByPath, Action<int> reportCurrentItem)
        : IFileOperationProgressSink
    {
        public Dictionary<int, int> Results { get; } = [];

        public int StartOperations() => 0;
        public int FinishOperations(int hrResult) => 0;
        public int PreRenameItem(uint dwFlags, IShellItem psiItem, string? pszNewName) => 0;
        public int PostRenameItem(uint dwFlags, IShellItem psiItem, string? pszNewName, int hrRename, IShellItem? psiNewlyCreated) => 0;
        public int PreMoveItem(uint dwFlags, IShellItem psiItem, IShellItem psiDestinationFolder, string? pszNewName) => 0;
        public int PostMoveItem(uint dwFlags, IShellItem psiItem, IShellItem psiDestinationFolder, string? pszNewName, int hrMove, IShellItem? psiNewlyCreated) => 0;
        public int PreCopyItem(uint dwFlags, IShellItem psiItem, IShellItem psiDestinationFolder, string? pszNewName) => 0;
        public int PostCopyItem(uint dwFlags, IShellItem psiItem, IShellItem psiDestinationFolder, string? pszNewName, int hrCopy, IShellItem? psiNewlyCreated) => 0;
        public int PreNewItem(uint dwFlags, IShellItem psiDestinationFolder, string? pszNewName) => 0;
        public int PostNewItem(uint dwFlags, IShellItem psiDestinationFolder, string? pszNewName, string? pszTemplateName, uint dwFileAttributes, int hrNew, IShellItem? psiNewItem) => 0;
        public int UpdateProgress(uint iWorkTotal, uint iWorkSoFar) => 0;
        public int ResetTimer() => 0;
        public int PauseTimer() => 0;
        public int ResumeTimer() => 0;

        public int PreDeleteItem(uint dwFlags, IShellItem psiItem)
        {
            if (TryResolveIndex(psiItem, out var index))
                reportCurrentItem(index);
            return 0;
        }

        public int PostDeleteItem(uint dwFlags, IShellItem psiItem, int hrDelete, IShellItem? psiNewlyCreated)
        {
            if (TryResolveIndex(psiItem, out var index))
                Results[index] = hrDelete;
            return 0;
        }

        private bool TryResolveIndex(IShellItem? item, out int index)
        {
            index = -1;
            if (item is null) return false;
            var pointer = IntPtr.Zero;
            try
            {
                if (item.GetDisplayName(SigdnFileSysPath, out pointer) < 0 || pointer == IntPtr.Zero)
                    return false;
                var raw = Marshal.PtrToStringUni(pointer);
                if (string.IsNullOrWhiteSpace(raw)) return false;
                var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw));
                return indexByPath.TryGetValue(normalized, out index);
            }
            catch
            {
                return false;
            }
            finally
            {
                if (pointer != IntPtr.Zero) Marshal.FreeCoTaskMem(pointer);
            }
        }
    }

    [DllImport("shell32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(
        [MarshalAs(UnmanagedType.LPWStr)] string pszName,
        IntPtr pbc,
        out IntPtr ppidl,
        uint sfgaoIn,
        out uint psfgaoOut);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHCreateShellItemArrayFromIDLists(
        uint cidl,
        [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] IntPtr[] rgpidl,
        [MarshalAs(UnmanagedType.IUnknown)] out object? ppsiItemArray);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern void ILFree(IntPtr pidl);

    [ComImport]
    [Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        [PreserveSig] int BindToHandler(IntPtr pbc, in Guid bhid, in Guid riid, out IntPtr ppv);
        [PreserveSig] int GetParent(out IShellItem ppsi);
        [PreserveSig] int GetDisplayName(uint sigdnName, out IntPtr ppszName);
        [PreserveSig] int GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
        [PreserveSig] int Compare(IShellItem psi, uint hint, out int piOrder);
    }

    [ComImport]
    [Guid("04b0f1a7-9490-44bc-96e1-4296a31252e2")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperationProgressSink
    {
        [PreserveSig] int StartOperations();
        [PreserveSig] int FinishOperations(int hrResult);
        [PreserveSig] int PreRenameItem(uint dwFlags, IShellItem psiItem, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName);
        [PreserveSig] int PostRenameItem(uint dwFlags, IShellItem psiItem, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName, int hrRename, IShellItem? psiNewlyCreated);
        [PreserveSig] int PreMoveItem(uint dwFlags, IShellItem psiItem, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName);
        [PreserveSig] int PostMoveItem(uint dwFlags, IShellItem psiItem, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName, int hrMove, IShellItem? psiNewlyCreated);
        [PreserveSig] int PreCopyItem(uint dwFlags, IShellItem psiItem, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName);
        [PreserveSig] int PostCopyItem(uint dwFlags, IShellItem psiItem, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName, int hrCopy, IShellItem? psiNewlyCreated);
        [PreserveSig] int PreDeleteItem(uint dwFlags, IShellItem psiItem);
        [PreserveSig] int PostDeleteItem(uint dwFlags, IShellItem psiItem, int hrDelete, IShellItem? psiNewlyCreated);
        [PreserveSig] int PreNewItem(uint dwFlags, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName);
        [PreserveSig] int PostNewItem(uint dwFlags, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName, [MarshalAs(UnmanagedType.LPWStr)] string? pszTemplateName, uint dwFileAttributes, int hrNew, IShellItem? psiNewItem);
        [PreserveSig] int UpdateProgress(uint iWorkTotal, uint iWorkSoFar);
        [PreserveSig] int ResetTimer();
        [PreserveSig] int PauseTimer();
        [PreserveSig] int ResumeTimer();
    }

    [ComImport]
    [Guid("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        [PreserveSig] int Advise(IFileOperationProgressSink pfops, out uint pdwCookie);
        [PreserveSig] int Unadvise(uint dwCookie);
        [PreserveSig] int SetOperationFlags(uint dwOperationFlags);
        [PreserveSig] int SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string pszMessage);
        [PreserveSig] int SetProgressDialog([MarshalAs(UnmanagedType.IUnknown)] object? popd);
        [PreserveSig] int SetProperties([MarshalAs(UnmanagedType.IUnknown)] object? pproparray);
        [PreserveSig] int SetOwnerWindow(IntPtr hwndOwner);
        [PreserveSig] int ApplyPropertiesToItem(IShellItem psiItem);
        [PreserveSig] int ApplyPropertiesToItems([MarshalAs(UnmanagedType.IUnknown)] object punkItems);
        [PreserveSig] int RenameItem(IShellItem psiItem, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName, IFileOperationProgressSink? pfopsItem);
        [PreserveSig] int RenameItems([MarshalAs(UnmanagedType.IUnknown)] object pUnkItems, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName);
        [PreserveSig] int MoveItem(IShellItem psiItem, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName, IFileOperationProgressSink? pfopsItem);
        [PreserveSig] int MoveItems([MarshalAs(UnmanagedType.IUnknown)] object punkItems, IShellItem psiDestinationFolder);
        [PreserveSig] int CopyItem(IShellItem psiItem, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? pszCopyName, IFileOperationProgressSink? pfopsItem);
        [PreserveSig] int CopyItems([MarshalAs(UnmanagedType.IUnknown)] object punkItems, IShellItem psiDestinationFolder);
        [PreserveSig] int DeleteItem(IShellItem psiItem, IFileOperationProgressSink? pfopsItem);
        [PreserveSig] int DeleteItems([MarshalAs(UnmanagedType.IUnknown)] object punkItems);
        [PreserveSig] int NewItem(IShellItem psiDestinationFolder, uint dwFileAttributes, [MarshalAs(UnmanagedType.LPWStr)] string pszName, [MarshalAs(UnmanagedType.LPWStr)] string? pszTemplateName, IFileOperationProgressSink? pfopsItem);
        [PreserveSig] int PerformOperations();
        [PreserveSig] int GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool pfAnyOperationsAborted);
    }

    public static string AvailableName(string directory, string name, bool folder, string? extensionOverride = null)
    {
        var path = Path.Combine(directory, name);
        if (!Exists(path)) return path;
        var extension = folder ? "" : extensionOverride ?? Path.GetExtension(name);
        var stem = name[..(name.Length - extension.Length)];
        for (var number = 1; ; number++)
        {
            var suffix = number == 1 ? " - 副本" : $" - 副本 ({number})";
            path = Path.Combine(directory, stem + suffix + extension);
            if (!Exists(path)) return path;
        }
    }

    public static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.EndsWith(' ') || name.EndsWith('.') ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new IOException("请输入有效的文件名。");
    }

    public static bool SamePath(string a, string b) => string.Equals(
        Path.TrimEndingDirectorySeparator(a), Path.TrimEndingDirectorySeparator(b), StringComparison.OrdinalIgnoreCase);

    private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);
}
