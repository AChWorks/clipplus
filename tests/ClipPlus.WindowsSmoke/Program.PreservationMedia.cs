using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Windows;
using ClipPlus;
using ClipPlus.Core;
using OleDataObject = System.Runtime.InteropServices.ComTypes.IDataObject;
using WpfDataObject = System.Windows.DataObject;

internal static partial class Program
{
    [DllImport("ole32.dll")]
    private static extern int OleSetClipboard([MarshalAs(UnmanagedType.Interface)] OleDataObject? data);
    [DllImport("ole32.dll")]
    private static extern int OleFlushClipboard();
    [DllImport("ole32.dll")]
    private static extern int CreateStreamOnHGlobal(nint memory, [MarshalAs(UnmanagedType.Bool)] bool deleteOnRelease,
        out IStream stream);
    [DllImport("gdi32.dll")]
    private static extern uint GetObjectType(nint handle);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GdiFlush();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetGuiResources(nint process, uint flags);

    private static void VerifyPreservationMedia(nint source, WindowsClipboard clipboard, ClipPayload selected, uint process)
    {
        void Begin()
        {
            Retry(() =>
            {
                for (var i = 0; ; i++)
                {
                    if (clipboard.BeginPreservedPaste(selected, process, () => true)) return;
                    if (i >= 5) throw new InvalidOperationException("Media snapshot did not stabilize.");
                }
            });
        }
        void Restore()
        {
            clipboard.MarkPasteSent();
            Check(ReadText(source) == selected.Text, "selected clip available over native media");
            Retry(() => Check(clipboard.RestorePreservedClipboard(), "media original restored"));
        }
        var path = Path.Combine(Path.GetTempPath(), "ClipPlus synthetic file.txt");
        var files = new StringCollection { path };
        var rich = @"{\rtf1\ansi Synthetic rich fixture}";
        var data = new WpfDataObject();
        data.SetFileDropList(files);
        data.SetData(DataFormats.Rtf, rich);
        Retry(() => Clipboard.SetDataObject(data, true));
        Begin();
        Restore();
        Check(Clipboard.GetFileDropList().Cast<string>().SequenceEqual(new[] { path }),
            "static file list recovered through OLE consumer");
        Check((Clipboard.GetData(DataFormats.Rtf) as string)?.TrimEnd('\0') == rich,
            "registered rich format recovered through OLE consumer");
        Check(Native.IsClipboardFormatAvailable(15), "native CF_HDROP remains available");

        // Use a real GDI handle rather than a managed image surrogate.
        using var bitmap = new Bitmap(4, 4);
        bitmap.SetPixel(1, 2, System.Drawing.Color.OrangeRed);
        using var currentProcess = System.Diagnostics.Process.GetCurrentProcess();
        uint GdiCount()
        {
            Check(GdiFlush(), "flush native GDI operations");
            var count = GetGuiResources(currentProcess.Handle, 0);
            if (count == 0) throw Native.Error("Read current process GDI resource count");
            return count;
        }

        // Establish the actual behavior of this OS for an OLE-cloned bitmap.
        // GDI can cache handles even after a successful DeleteObject. A stale
        // GetObjectType result alone cannot establish leaked application ownership.
        nint controlBitmap = bitmap.GetHbitmap();
        try
        {
            var controlClone = Native.OleDuplicateData(controlBitmap, 2, 2);
            Check(controlClone != 0 && controlClone != controlBitmap, "independent native bitmap clone");
            Check(Native.DeleteObject(controlClone), "direct DeleteObject accepts independent OLE bitmap clone");
            Check(GdiFlush(), "flush direct bitmap deletion");
            Console.WriteLine($"GDI control: deleted clone handle type={GetObjectType(controlClone)}");
        }
        finally { Native.DeleteObject(controlBitmap); }

        nint handle = bitmap.GetHbitmap();
        try
        {
            Retry(() =>
            {
                if (!Native.OpenClipboard(source)) throw Native.Error("Open GDI fixture clipboard");
                try
                {
                    if (!Native.EmptyClipboard()) throw Native.Error("Empty GDI fixture clipboard");
                    if (Native.SetClipboardData(2, handle) == 0) throw Native.Error("Publish GDI bitmap");
                    handle = 0;
                }
                finally { Native.CloseClipboard(); }
            });
        }
        finally { if (handle != 0) Native.DeleteObject(handle); }
        Begin();
        void FailBitmapPublication()
        {
            nint failedHandle = 0;
            try
            {
                Retry(() => clipboard.RestorePreservedClipboard((id, value) =>
                {
                    if (id != 2) return Native.SetClipboardData(id, value);
                    failedHandle = value;
                    throw new Win32Exception(8, "Injected GDI publication failure");
                }));
                throw new InvalidOperationException("GDI publication fault ignored.");
            }
            catch (Win32Exception ex) when (failedHandle != 0 && ex.NativeErrorCode == 8 &&
                ex.Message == "Injected GDI publication failure") { }
            if (!clipboard.PreservationPending || failedHandle == 0)
                throw new InvalidOperationException("Failed bitmap publication lost the original snapshot or did not inject.");
        }

        // Warm platform caches once, then require no growth in the actual
        // process GDI resource count across repeated identical fault paths.
        // A leaked clone per failure would grow this count.
        for (var i = 0; i < 4; i++) FailBitmapPublication();
        var baselineGdi = GdiCount();
        for (var i = 0; i < 32; i++) FailBitmapPublication();
        var afterGdi = GdiCount();
        Console.WriteLine($"GDI cleanup: warmed baseline={baselineGdi}, after 32 injected failures={afterGdi}");
        Check(afterGdi <= baselineGdi && clipboard.PreservationPending,
            "repeated failed GDI publications do not leak process GDI resources; original snapshot retained");
        Retry(() => Check(clipboard.RestorePreservedClipboard(), "retry GDI restoration"));
        Retry(() =>
        {
            if (!Native.OpenClipboard(source)) throw Native.Error("Open restored GDI bitmap");
            try
            {
                var restored = Native.GetClipboardData(2);
                Check(restored != 0 && GetObjectType(restored) == 7, "restored actual HBITMAP handle");
                using var image = Image.FromHbitmap(restored);
                Check(image.GetPixel(1, 2).ToArgb() == System.Drawing.Color.OrangeRed.ToArgb(),
                    "GDI bitmap pixel preserved");
            }
            finally { Native.CloseClipboard(); }
        });

        VerifyImageSnapshots(source, clipboard, selected, process, Begin, Restore);

        var format = Native.RegisterClipboardFormat("ClipPlus flat OLE synthetic fixture");
        // Use a complete deterministic binary representation, not a
        // string with an ambiguous allocator-aligned tail.
        var bytes = Enumerable.Range(1, 64).Select(value => (byte)value).ToArray();
        var equivalent = new FixtureDataObject(format, bytes, TYMED.TYMED_HGLOBAL | TYMED.TYMED_ISTREAM);
        SetOleClipboard(equivalent);
        // Flush through the actual OLE platform, not through ClipPlus. The
        // resulting static data object must retain the advertised flat
        // alternatives and expose a real, materialized native representation.
        Retry(() =>
        {
            var hr = OleFlushClipboard();
            if (hr == unchecked((int)0x800401D0))
                throw new Win32Exception(170, "OLE clipboard busy during fixture flush");
            Marshal.ThrowExceptionForHR(hr);
        });
        var originalNative = ReadNative(source, format);
        Check(originalNative.Take(bytes.Length).SequenceEqual(bytes) &&
            originalNative.Skip(bytes.Length).All(value => value == 0),
            "OLE fixture independently materializes complete native data");
        Marshal.ThrowExceptionForHR(Native.OleGetClipboard(out var originalOle));
        try
        {
            var enumeration = originalOle.EnumFormatEtc(DATADIR.DATADIR_GET);
            try
            {
                var entry = new FORMATETC[1];
                var fetched = new int[1];
                TYMED advertised = 0;
                while (enumeration.Next(1, entry, fetched) == 0)
                {
                    if ((ushort)entry[0].cfFormat == format) advertised |= entry[0].tymed;
                    if (entry[0].ptd != IntPtr.Zero) Marshal.FreeCoTaskMem(entry[0].ptd);
                }
                Console.WriteLine($"OLE static fixture: advertised={advertised}, native bytes={originalNative.Length}");
                Check((advertised & (TYMED.TYMED_HGLOBAL | TYMED.TYMED_ISTREAM)) ==
                    (TYMED.TYMED_HGLOBAL | TYMED.TYMED_ISTREAM),
                    "static OLE fixture actually advertises equivalent multi-medium data");
            }
            finally { if (Marshal.IsComObject(enumeration)) Marshal.ReleaseComObject(enumeration); }
        }
        finally { if (Marshal.IsComObject(originalOle)) Marshal.ReleaseComObject(originalOle); }
        var originalFlat = ReadFlatOle(format);
        Check(originalFlat.Global.SequenceEqual(bytes) && originalFlat.Length == bytes.Length && originalFlat.Position == bytes.Length &&
            originalFlat.Stream.SequenceEqual(bytes), "original equivalent OLE allocation, logical length and bytes verified");
        Begin();
        Restore();
        Check(ReadNative(source, format).SequenceEqual(originalNative),
            "equivalent flat OLE multi-medium native bytes restored exactly");
        var restoredFlat = ReadFlatOle(format);
        Check(restoredFlat.Global.SequenceEqual(originalFlat.Global) &&
            restoredFlat.Length == originalFlat.Length && restoredFlat.Position == originalFlat.Position &&
            restoredFlat.Stream.SequenceEqual(originalFlat.Stream),
            "restored equivalent OLE allocation, stream length and content agree");

        // Exercise exact descriptor order directly as well as native OLE.
        // Windows can normalize the descriptors exposed by OleGetClipboard.
        var both = TYMED.TYMED_HGLOBAL | TYMED.TYMED_ISTREAM;
        foreach (var order in new[] { new[] { TYMED.TYMED_ISTREAM, TYMED.TYMED_HGLOBAL },
                                      new[] { TYMED.TYMED_HGLOBAL, TYMED.TYMED_ISTREAM } })
        {
            var split = new FixtureDataObject(format, bytes, both, descriptors: order);
            using (var snapshot = clipboard.ReadStaticOleFormats(split))
            using (var native = new WindowsClipboard.NativeFormats())
            {
                var query = FixtureDataObject.Format(format, TYMED.TYMED_HGLOBAL);
                split.GetData(ref query, out var expected);
                try
                {
                    Check(snapshot.TryTransfer(format, expected.unionmember, native),
                        $"separate equivalent OLE descriptors accepted with {order[0]} first");
                }
                finally { Native.ReleaseStgMedium(ref expected); }
            }
            try
            {
                using var unexpected = clipboard.ReadStaticOleFormats(new FixtureDataObject(format, bytes, both,
                    differingStream: true, descriptors: order));
                throw new InvalidOperationException("Unequal split media accepted.");
            }
            catch (ClipboardPreservationException ex)
            {
                Check(ex.Reason == PreservationFailure.StreamContent && !ex.Retryable,
                    "split descriptors still require equivalent bytes");
            }
            SetOleClipboard(split);
            Retry(() => AddNativeFormat(source, format, bytes));
            Begin();
            Restore();
            Check(ReadNative(source, format).SequenceEqual(bytes), "split OLE native data restored");
            GC.KeepAlive(split);
        }
        foreach (var error in new[] { unchecked((int)0x8000000A), unchecked((int)0x8001010A), unchecked((int)0x80040064) })
        {
            try
            {
                using var unexpected = clipboard.ReadStaticOleFormats(new FixtureDataObject(format, bytes, both, getError: error));
                throw new InvalidOperationException("OLE read failure ignored.");
            }
            catch (ClipboardPreservationException ex)
            {
                Check(ex.Format == format && ex.Code == error && ex.Retryable == (error != unchecked((int)0x80040064)),
                    $"OLE read error classified 0x{error:X8}");
            }
        }

        // Do not flush the unequal source: flushing can normalize its media.
        // Verify the actual live OleGetClipboard result, not only constructor
        // parameters. Four zero bytes in the allocation are NOT proof that
        // they are padding outside the logical data transfer.
        var zeroTail = bytes.Take(60).Concat(new byte[4]).ToArray();
        void VerifyUnequalFlat(FixtureDataObject fixture, byte[] expectedGlobal, byte[] expectedStream, string scenario,
            long? transferPosition = null)
        {
            SetOleClipboard(fixture);
            var expectedPosition = transferPosition ?? expectedStream.LongLength;
            var offered = ReadFlatOle(format);
            Check(offered.Global.SequenceEqual(expectedGlobal) &&
                offered.Length == expectedStream.LongLength && offered.Position == expectedPosition &&
                offered.Stream.SequenceEqual(expectedStream),
                scenario + ": independently verified offered HGLOBAL and IStream");
            // OLE may independently choose the stream for native delayed
            // materialization, hiding the original verification defect.
            // Publish the source's actual HGLOBAL representation explicitly
            // without EmptyClipboard or replacing its OLE owner. This is a
            // legitimate Win32 same-owner update, not a mocked product input.
            var sourceOwner = Native.GetClipboardOwner();
            Retry(() => AddNativeFormat(source, format, expectedGlobal));
            Check(Native.GetClipboardOwner() == sourceOwner, scenario + ": original OLE owner retained during fixture setup");
            var nativeBefore = ReadNative(source, format);
            Check(nativeBefore.SequenceEqual(expectedGlobal), scenario + ": native projection independently verified");
            // Recheck after native publication to ensure that the live
            // OLE object still exposes the intended unequal representations.
            var original = ReadFlatOle(format);
            Check(original.Global.SequenceEqual(expectedGlobal) && original.Length == expectedStream.LongLength && original.Position == expectedPosition &&
                original.Stream.SequenceEqual(expectedStream), scenario + ": live OLE discrepancy survives native read");
            var owner = Native.GetClipboardOwner();
            var sequence = clipboard.Sequence;
            var reachedPublication = false;
            var rejected = false;
            Retry(() =>
            {
                try
                {
                    clipboard.BeginPreservedPaste(selected, process, () =>
                    {
                        reachedPublication = true;
                        return false; // never replace the source in this regression
                    });
                }
                catch (ClipboardPreservationException) { rejected = true; }
            });
            Check(rejected && !reachedPublication && !clipboard.PreservationPending,
                scenario + ": refuses before EmptyClipboard");
            Check(Native.GetClipboardOwner() == owner && clipboard.Sequence == sequence &&
                ReadNative(source, format).SequenceEqual(nativeBefore),
                scenario + ": original owner, generation and native bytes unchanged");
            var after = ReadFlatOle(format);
            Check(after.Global.SequenceEqual(original.Global) && after.Length == original.Length &&
                after.Position == original.Position && after.Stream.SequenceEqual(original.Stream),
                scenario + ": original OLE media and logical length unchanged");
        }

        VerifyUnequalFlat(new FixtureDataObject(format, zeroTail, TYMED.TYMED_HGLOBAL | TYMED.TYMED_ISTREAM,
            streamLength: 60), zeroTail, zeroTail.Take(60).ToArray(), "shorter stream with zero allocation tail");
        var different = (byte[])bytes.Clone();
        different[0] ^= 0xFF;
        VerifyUnequalFlat(new FixtureDataObject(format, bytes, TYMED.TYMED_HGLOBAL | TYMED.TYMED_ISTREAM,
            differingStream: true), bytes, different, "different stream bytes");

        VerifyUnequalFlat(new FixtureDataObject(format, bytes, TYMED.TYMED_HGLOBAL | TYMED.TYMED_ISTREAM,
            transferPosition: 60), bytes, bytes, "partial OLE transfer boundary", transferPosition: 60);

        foreach (var fixture in new[]
        {
            new FixtureDataObject(Native.RegisterClipboardFormat("FileContents"), bytes, TYMED.TYMED_HGLOBAL, index: 0),
            new FixtureDataObject(format, bytes, TYMED.TYMED_ISTREAM)
        })
        {
            SetOleClipboard(fixture);
            var owner = Native.GetClipboardOwner();
            try
            {
                Begin();
                throw new InvalidOperationException("Non-reconstructable OLE transfer accepted.");
            }
            catch (ClipboardPreservationException) { }
            Check(!clipboard.PreservationPending && Native.GetClipboardOwner() == owner,
                "non-equivalent, indexed or stream-only OLE transfer left untouched");
        }
        GC.KeepAlive(equivalent);
    }

    private static void VerifyImageSnapshots(nint source, WindowsClipboard clipboard, ClipPayload selected,
        uint process, Action begin, Action restore)
    {
        var jxl = Native.RegisterClipboardFormat("image/jxl");
        foreach (var size in new[] { 31, 4097, 65533, 1048579, 8388608 })
        {
            var pixels = new byte[size];
            new Random(23).NextBytes(pixels);
            var provider = new FixtureDataObject(jxl, pixels, TYMED.TYMED_HGLOBAL, fixedMemory: true);
            SetOleClipboard(provider);
            var before = GC.GetTotalMemory(true);
            var startedAt = System.Diagnostics.Stopwatch.StartNew();
            begin();
            var delta = GC.GetTotalMemory(false) - before;
            restore();
            Console.WriteLine($"JXL size={size} requests={provider.Requests} elapsed={startedAt.ElapsedMilliseconds}ms managedDelta={delta}");
            Check(ReadNative(source, jxl).AsSpan().SequenceEqual(pixels), "fixed HGLOBAL preserved including final byte");
        }

        var multi = PublishLargeImages(source);
        using (var current = System.Diagnostics.Process.GetCurrentProcess())
        {
            var managed = GC.GetTotalMemory(true);
            current.Refresh();
            var cpu = current.TotalProcessorTime;
            var initial = current.PrivateMemorySize64;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            begin();
            var staged = GC.GetTotalMemory(false) - managed;
            current.Refresh();
            var privateDelta = current.PrivateMemorySize64 - initial;
            restore();
            var reads = multi.Requests();
            for (var repeat = 0; repeat < 4; repeat++)
            {
                begin();
                restore();
            }
            clock.Stop();
            current.Refresh();
            Console.WriteLine($"JXL multi 5 pastes: requests={multi.Requests()} managedDelta={staged} privateDelta={privateDelta} " +
                $"elapsed={clock.ElapsedMilliseconds}ms cpu={(current.TotalProcessorTime - cpu).TotalMilliseconds:F1}ms");
            Check(reads == multi.Requests(), "repeated restores require no more provider calls");
            multi.Verify();
        }

        // Force a real same-owner disagreement without changing OLE data.
        var conflict = new byte[8193];
        foreach (var length in new[] { conflict.Length, conflict.Length + 1 })
        {
            var wrong = new byte[length];
            if (length == conflict.Length) wrong[length - 1] = 1;
            var provider = new FixtureDataObject(jxl, conflict, TYMED.TYMED_HGLOBAL, firstRenderDelayMs: 300);
            SetOleClipboard(provider);
            Retry(() => AddNativeFormat(source, jxl, wrong));
            var sequence = clipboard.Sequence;
            var owner = Native.GetClipboardOwner();
            var reachedPublication = false;
            var budget = AfterContention();
            for (var attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    var success = clipboard.TryBeginPreservedPaste(selected, process,
                        () => reachedPublication = true, attempt + 1, budget);
                    Check(!success && attempt == 0, "JXL disagreement allows only one fresh read");
                }
                catch (ClipboardPreservationException ex)
                {
                    var expected = length == conflict.Length ? PreservationFailure.OleNativeMismatch : PreservationFailure.OleNativeLength;
                    Check(attempt == 1 && ex.Reason == expected && ex.Format == jxl &&
                        ex.Diagnostic.EndsWith($" firstMismatchFormat={jxl}", StringComparison.Ordinal),
                        $"persistent JXL disagreement classified: {ex.Diagnostic}");
                }
                Check(!reachedPublication && !clipboard.PreservationPending && clipboard.Sequence == sequence &&
                    Native.GetClipboardOwner() == owner && ReadNative(source, jxl).AsSpan().SequenceEqual(wrong),
                    "conflicting JXL leaves original owner, bytes and generation intact");
            }
            Check(provider.Requests == 2, "no unbounded render retries");
        }

        // Exercise a multi-block discrepancy and preserve an independent
        // Windows bitmap even when OLE has no descriptor for that bitmap.
        var opaque = new byte[16391];
        new Random(23).NextBytes(opaque);
        var nativeJxl = (byte[])opaque.Clone();
        nativeJxl[3] ^= 1;
        nativeJxl[nativeJxl.Length - 1] ^= 1;
        var dib = new byte[44];
        BitConverter.GetBytes(40).CopyTo(dib, 0);
        BitConverter.GetBytes(1).CopyTo(dib, 4);
        BitConverter.GetBytes(1).CopyTo(dib, 8);
        BitConverter.GetBytes((ushort)1).CopyTo(dib, 12);
        BitConverter.GetBytes((ushort)24).CopyTo(dib, 14);
        BitConverter.GetBytes(4).CopyTo(dib, 20);
        dib[40] = 0x77;
        var custom = Native.RegisterClipboardFormat("ClipPlus synthetic alternate");
        foreach (var scenario in new[] { "bitmap", "unrelated", "stream", "other conflict", "new copy", "focus" })
        {
            var id = scenario == "unrelated" ? custom : jxl;
            var media = scenario == "stream" ? TYMED.TYMED_HGLOBAL | TYMED.TYMED_ISTREAM : TYMED.TYMED_HGLOBAL;
            var extras = scenario == "other conflict" ? new Dictionary<uint, byte[]> { [custom] = opaque } : null;
            var provider = new FixtureDataObject(id, opaque, media, extraGlobals: extras);
            SetOleClipboard(provider);
            Retry(() => AddNativeFormat(source, id, nativeJxl));
            Retry(() => AddNativeFormat(source, 8, dib));
            if (extras != null) Retry(() => AddNativeFormat(source, custom, nativeJxl));
            var budget = new WindowsClipboard.PasteRetryBudget();
            Check(!clipboard.TryBeginPreservedPaste(selected, process, () => true, 0, budget) &&
                !clipboard.PreservationPending, $"first comparison leaves clipboard intact: {scenario}");
            if (scenario == "new copy")
                Retry(() => AddNativeFormat(source, custom, new byte[4]));
            var before = clipboard.Sequence;
            var owner = Native.GetClipboardOwner();
            try
            {
                var pasted = clipboard.TryBeginPreservedPaste(selected, process, () => scenario != "focus", 1, budget);
                if (scenario == "bitmap")
                {
                    Check(pasted, "repeated JXL mismatch with independent bitmap permits paste");
                    restore();
                    Check(ReadNative(source, id).SequenceEqual(nativeJxl) && ReadNative(source, 8).SequenceEqual(dib),
                        "native JXL first and last chunks and DIB restored exactly");
                    continue;
                }
                Check(!pasted && scenario == "focus", "focus loss prevented image fallback");
            }
            catch (ClipboardPreservationException ex)
            {
                Check(scenario is "unrelated" or "stream" or "other conflict" or "new copy" &&
                    ex.Reason == PreservationFailure.OleNativeMismatch &&
                    ex.Format == (extras == null ? id : custom), $"conflict refused: {scenario} {ex.Diagnostic}");
            }
            Check(!clipboard.PreservationPending && before == clipboard.Sequence && owner == Native.GetClipboardOwner() &&
                ReadNative(source, id).SequenceEqual(nativeJxl), $"no replacement: {scenario}");
        }

        var exhausted = new WindowsClipboard.PasteRetryBudget();
        var discrepancy = new ClipboardPreservationException(PreservationFailure.OleNativeMismatch, jxl);
        Check(!exhausted.TryReserveRetry(discrepancy, WindowsClipboard.PasteRetries),
            "a late first disagreement cannot extend the total attempt cap");
        var expired = new WindowsClipboard.PasteRetryBudget();
        System.Threading.Thread.Sleep(300);
        Check(!expired.TryReserveRetry(new ClipboardPreservationException(PreservationFailure.NativeRead, jxl), 1),
            "slow native read failures keep the transient deadline");

        var verify = PublishDivergentImage(source, persistent: false);
        var retryBudget = AfterContention();
        for (var attempt = 0; ; attempt++)
        {
            if (clipboard.TryBeginPreservedPaste(selected, process, () => true, attempt + 1, retryBudget)) break;
            Check(attempt == 0 && !clipboard.PreservationPending, "JXL single clean retry");
        }
        restore();
        verify();
        for (var repeat = 0; repeat < 3; repeat++)
        {
            begin();
            restore();
        }
        verify();

        WindowsClipboard.PasteRetryBudget AfterContention()
        {
            // OleGetClipboard may satisfy a failed IDataObject request from
            // Win32. Hold the real clipboard before either path can read it.
            using var acquired = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var holder = Task.Run(() =>
            {
                Retry(() => { if (!Native.OpenClipboard(0)) throw Native.Error("Hold image clipboard"); });
                try
                {
                    acquired.Set();
                    if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Image clipboard hold timed out.");
                }
                finally { Native.CloseClipboard(); }
            });
            try
            {
                if (!acquired.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Image clipboard not acquired.");
                var budget = new WindowsClipboard.PasteRetryBudget();
                try
                {
                    clipboard.TryBeginPreservedPaste(selected, process, () => true, 0, budget);
                    throw new InvalidOperationException("Initial clipboard contention did not propagate.");
                }
                catch (Win32Exception ex) when (WindowsClipboard.IsBusy(ex))
                {
                    Check(!clipboard.PreservationPending, "contention before first comparison leaves no pending data");
                    return budget;
                }
            }
            finally
            {
                release.Set();
                holder.GetAwaiter().GetResult();
            }
        }
    }

    private static void SetOleClipboard(OleDataObject value)
    {
        Retry(() =>
        {
            var hr = OleSetClipboard(value);
            if (hr == unchecked((int)0x800401D0))
                throw new Win32Exception(170, "OLE clipboard busy in synthetic fixture");
            Marshal.ThrowExceptionForHR(hr);
        });
    }

    internal static (Func<int> Requests, Action Verify) PublishLargeImages(nint source)
    {
        var jxl = Native.RegisterClipboardFormat("image/jxl");
        // Model a Qt-style provider offering several encodings plus a
        // marker. Opaque synthetic buffers exercise transfer, not decoding.
        var large = new byte[8 * 1024 * 1024];
        var alternatives = new Dictionary<uint, byte[]>
        {
            [Native.RegisterClipboardFormat("image/jpeg")] = new byte[4 * 1024 * 1024 + 1],
            [Native.RegisterClipboardFormat("image/png")] = new byte[6 * 1024 * 1024 + 3],
            [Native.RegisterClipboardFormat("application/x-td-use-jpeg")] = new byte[] { 49 }
        };
        var random = new Random(23);
        random.NextBytes(large);
        foreach (var alt in alternatives.Values.Where(value => value.Length > 1)) random.NextBytes(alt);
        var multi = new FixtureDataObject(jxl, large, TYMED.TYMED_HGLOBAL, fixedMemory: true, extraGlobals: alternatives);
        SetOleClipboard(multi);
        return (() => multi.Requests, () =>
            Check(ReadNative(source, jxl).AsSpan().SequenceEqual(large) &&
                alternatives.All(pair => ReadNative(source, pair.Key).AsSpan().SequenceEqual(pair.Value)),
                "multi-format images and marker restored exactly"));
    }

    internal static Action PublishDivergentImage(nint source, bool persistent)
    {
        var jxl = Native.RegisterClipboardFormat("image/jxl");
        // Synthetic blue 8x8 JPEG XL image. Either only the first
        // request is stale, or both OLE renders disagree with Win32.
        var blue = Convert.FromBase64String("/wpBBgATiAIAuAC1nyAAABUqo4wbvJzr+fJDh8W0jesMbbVtYQljs70wSEg4atCaTezEYBgnlSQA");
        var stale = (byte[])blue.Clone();
        stale[stale.Length - 1] ^= 1;
        var png = Native.RegisterClipboardFormat("image/png");
        var pngBytes = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAgAAAAICAIAAABLbSncAAAACXBIWXMAAAABAAAAAQBPJcTWAAAAEElEQVR4nGNgYPiLAw0pCQB38D9B1yccAwAAAABJRU5ErkJggg==");
        var alternate = persistent ? new Dictionary<uint, byte[]> { [png] = pngBytes } : null;
        var provider = new FixtureDataObject(jxl, persistent ? stale : blue, TYMED.TYMED_HGLOBAL,
            fixedMemory: true, firstRender: stale, firstRenderDelayMs: 300, extraGlobals: alternate);
        SetOleClipboard(provider);
        Retry(() => AddNativeFormat(source, jxl, blue));
        Retry(() => AddNativeFormat(source, png, pngBytes));
        return () =>
        {
            Console.WriteLine($"JXL persistent={persistent} requests={provider.Requests}");
            Check(provider.Requests == (persistent ? 4 : 2) && ReadNative(source, jxl).SequenceEqual(blue) &&
                ReadNative(source, png).SequenceEqual(pngBytes), $"JXL and PNG restored byte for byte, persistent={persistent}");
        };
    }

    // Inspect both actual OLE media independently of the production predicate.
    // Only synthetic test data is read or described by this fixture.
    private static (byte[] Global, long Length, long Position, byte[] Stream) ReadFlatOle(uint format)
    {
        Marshal.ThrowExceptionForHR(Native.OleGetClipboard(out var data));
        try
        {
            var globalQuery = FixtureDataObject.Format(format, TYMED.TYMED_HGLOBAL);
            data.GetData(ref globalQuery, out var globalMedium);
            byte[] global;
            try
            {
                Check(globalMedium.tymed == TYMED.TYMED_HGLOBAL, "actual OLE HGLOBAL medium");
                global = new byte[checked((int)Native.GlobalSize(globalMedium.unionmember))];
                var pointer = Native.GlobalLock(globalMedium.unionmember);
                if (pointer == 0) throw Native.Error("Inspect synthetic OLE global");
                try { Marshal.Copy(pointer, global, 0, global.Length); }
                finally { Native.GlobalUnlock(globalMedium.unionmember); }
            }
            finally { Native.ReleaseStgMedium(ref globalMedium); }

            var streamQuery = FixtureDataObject.Format(format, TYMED.TYMED_ISTREAM);
            data.GetData(ref streamQuery, out var streamMedium);
            object? instance = null;
            var countPointer = Marshal.AllocCoTaskMem(sizeof(long));
            try
            {
                Check(streamMedium.tymed == TYMED.TYMED_ISTREAM, "actual OLE IStream medium");
                instance = Marshal.GetObjectForIUnknown(streamMedium.unionmember);
                var stream = (IStream)instance;
                stream.Stat(out var stat, 1);
                stream.Seek(0, 1, countPointer);
                var transferPosition = Marshal.ReadInt64(countPointer);
                stream.Seek(0, 0, IntPtr.Zero);
                var buffer = new byte[256];
                using var content = new MemoryStream();
                while (true)
                {
                    Marshal.WriteInt32(countPointer, 0);
                    stream.Read(buffer, buffer.Length, countPointer);
                    var count = Marshal.ReadInt32(countPointer);
                    Check(count >= 0 && count <= buffer.Length, "valid synthetic stream read count");
                    if (count == 0) break;
                    content.Write(buffer, 0, count);
                }
                Console.WriteLine($"OLE observed: allocation={global.Length}, logical length={stat.cbSize}, bytes read={content.Length}, returned position={transferPosition}");
                return (global, stat.cbSize, transferPosition, content.ToArray());
            }
            finally
            {
                Marshal.FreeCoTaskMem(countPointer);
                if (instance is not null && Marshal.IsComObject(instance)) Marshal.ReleaseComObject(instance);
                Native.ReleaseStgMedium(ref streamMedium);
            }
        }
        finally { if (Marshal.IsComObject(data)) Marshal.ReleaseComObject(data); }
    }

    // Native OLE fixture offers equivalent or intentionally distinct flat
    // media without deserializing any managed clipboard object.
    [ComVisible(true)]
    private sealed class FixtureDataObject(uint id, byte[] bytes, TYMED media, int index = -1,
        bool differingStream = false, int? streamLength = null, int? transferPosition = null,
        TYMED[]? descriptors = null, int? getError = null, bool fixedMemory = false, byte[]? firstRender = null,
        Dictionary<uint, byte[]>? extraGlobals = null, int firstRenderDelayMs = 0) : OleDataObject
    {
        internal int Requests { get; private set; }
        internal static FORMATETC Format(uint id, TYMED medium, int index = -1) => new()
        {
            cfFormat = unchecked((short)id), dwAspect = DVASPECT.DVASPECT_CONTENT,
            lindex = index, tymed = medium, ptd = IntPtr.Zero
        };

        public int QueryGetData(ref FORMATETC format) =>
            format.lindex == index && ((ushort)format.cfFormat == id ? (format.tymed & media) != 0 :
                extraGlobals?.ContainsKey((ushort)format.cfFormat) == true && (format.tymed & TYMED.TYMED_HGLOBAL) != 0)
                ? 0 : unchecked((int)0x80040064);

        public void GetData(ref FORMATETC format, out STGMEDIUM medium)
        {
            if (getError is int error) throw new COMException("Synthetic OLE read failure", error);
            Marshal.ThrowExceptionForHR(QueryGetData(ref format));
            Requests++;
            // Model an encoder which takes longer than the transient read budget.
            if (Requests == 1 && firstRenderDelayMs > 0)
            {
                Console.WriteLine($"Synthetic first OLE render delay={firstRenderDelayMs}ms");
                System.Threading.Thread.Sleep(firstRenderDelayMs);
            }
            var rendered = (ushort)format.cfFormat != id ? extraGlobals![(ushort)format.cfFormat] :
                Requests == 1 && firstRender is not null ? firstRender : bytes;
            var global = Native.GlobalAlloc(fixedMemory ? 0u : 0x42u, (nuint)rendered.Length);
            if (global == 0) throw Native.Error("Allocate OLE fixture");
            try
            {
                var pointer = Native.GlobalLock(global);
                if (pointer == 0) throw Native.Error("Lock OLE fixture");
                var asStream = (format.tymed & TYMED.TYMED_HGLOBAL) == 0;
                try
                {
                    Marshal.Copy(rendered, 0, pointer, rendered.Length);
                    if (asStream && differingStream) Marshal.WriteByte(pointer, 0, (byte)(bytes[0] ^ 0xFF));
                }
                finally { Native.GlobalUnlock(global); }
                if (asStream)
                {
                    Marshal.ThrowExceptionForHR(CreateStreamOnHGlobal(global, true, out var stream));
                    global = 0;
                    try
                    {
                        var length = streamLength ?? bytes.Length;
                        stream.SetSize(length);
                        // IDataObject transfers through the position returned
                        // by GetData; return the complete logical stream.
                        stream.Seek(transferPosition ?? length, 0, IntPtr.Zero);
                        medium = new STGMEDIUM { tymed = TYMED.TYMED_ISTREAM, unionmember = Marshal.GetComInterfaceForObject(stream, typeof(IStream)) };
                    }
                    finally { if (Marshal.IsComObject(stream)) Marshal.ReleaseComObject(stream); }
                }
                else
                {
                    medium = new STGMEDIUM { tymed = TYMED.TYMED_HGLOBAL, unionmember = global };
                    global = 0;
                }
            }
            finally { if (global != 0) Native.GlobalFree(global); }
        }
        public IEnumFORMATETC EnumFormatEtc(DATADIR direction)
        {
            if (direction != DATADIR.DATADIR_GET) return new FormatEnumerator(Array.Empty<FORMATETC>());
            var formats = (descriptors ?? new[] { media }).Select(m => Format(id, m, index));
            if (extraGlobals is not null)
                formats = formats.Concat(extraGlobals.Keys.Select(key => Format(key, TYMED.TYMED_HGLOBAL)));
            return new FormatEnumerator(formats.ToArray());
        }
        public int GetCanonicalFormatEtc(ref FORMATETC input, out FORMATETC output)
        { output = input; output.ptd = IntPtr.Zero; return 0x00040130; }
        public void GetDataHere(ref FORMATETC format, ref STGMEDIUM medium)
        {
            Marshal.ThrowExceptionForHR(QueryGetData(ref format));
            if ((format.tymed & medium.tymed & media) == 0 || medium.unionmember == IntPtr.Zero)
                throw new COMException("Fixture medium mismatch", unchecked((int)0x80040069));
            if (medium.tymed == TYMED.TYMED_HGLOBAL)
            {
                var value = (ushort)format.cfFormat == id ? bytes : extraGlobals![(ushort)format.cfFormat];
                if (Native.GlobalSize(medium.unionmember) < (nuint)value.Length)
                    throw new COMException("Fixture global storage too small", unchecked((int)0x80030070));
                var pointer = Native.GlobalLock(medium.unionmember);
                if (pointer == 0) throw Native.Error("Lock provided fixture global");
                try { Marshal.Copy(value, 0, pointer, value.Length); }
                finally { Native.GlobalUnlock(medium.unionmember); }
                return;
            }
            if (medium.tymed == TYMED.TYMED_ISTREAM)
            {
                var obj = Marshal.GetObjectForIUnknown(medium.unionmember);
                try
                {
                    var stream = (IStream)obj;
                    var content = bytes.Take(streamLength ?? bytes.Length).ToArray();
                    if (differingStream) content[0] ^= 0xFF;
                    stream.Seek(0, 0, IntPtr.Zero);
                    stream.Write(content, content.Length, IntPtr.Zero);
                    stream.SetSize(content.Length);
                    stream.Seek(transferPosition ?? content.Length, 0, IntPtr.Zero);
                }
                finally { if (Marshal.IsComObject(obj)) Marshal.ReleaseComObject(obj); }
                return;
            }
            throw NotImplemented();
        }
        public void SetData(ref FORMATETC format, ref STGMEDIUM medium, bool release) => throw NotImplemented();
        public int DAdvise(ref FORMATETC format, ADVF flags, IAdviseSink sink, out int connection)
        { connection = 0; return unchecked((int)0x80040003); }
        public void DUnadvise(int connection) => throw NotImplemented();
        public int EnumDAdvise(out IEnumSTATDATA enumerator)
        { enumerator = null!; return unchecked((int)0x80040003); }
        private static COMException NotImplemented() => new("Fixture operation unsupported", unchecked((int)0x80004001));
    }

    [ComVisible(true)]
    private sealed class FormatEnumerator(FORMATETC[] values, int position = 0) : IEnumFORMATETC
    {
        private int _position = position;
        public int Next(int count, FORMATETC[] formats, int[] fetched)
        {
            var n = 0;
            while (n < count && _position < values.Length) formats[n++] = values[_position++];
            if (fetched is not null && fetched.Length > 0) fetched[0] = n;
            return n == count ? 0 : 1;
        }
        public int Skip(int count)
        {
            var skipped = Math.Min(count, values.Length - _position);
            _position += skipped;
            return skipped == count ? 0 : 1;
        }
        public int Reset() { _position = 0; return 0; }
        public void Clone(out IEnumFORMATETC copy) => copy = new FormatEnumerator(values, _position);
    }
}
