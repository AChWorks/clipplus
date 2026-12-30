// Compiled by Windows PowerShell during setup. No access to clipboard content.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace ClipPlusSetup
{
    public static class ProfileAccess
    {
        const int Full = (int)FileSystemRights.FullControl;
        const int OwnerMask = (int)(FileSystemRights.ReadPermissions | FileSystemRights.Synchronize);
        const AceFlags Propagate = AceFlags.ContainerInherit | AceFlags.ObjectInherit;
        const uint FileObject = 1, Owner = 1, Dacl = 4;
        const uint MaximumAllowed = 0x02000000, OpenExisting = 3;
        const uint BackupSemantics = 0x02000000, OpenReparsePoint = 0x00200000;
        static readonly HashSet<string> Files = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "history.db", "history.db-journal", "history.db-wal", "history.db-shm",
            "settings.json", "settings.json.tmp", "diagnostics.log", "diagnostics.log.previous", "ready.json"
        };

        [StructLayout(LayoutKind.Sequential)]
        struct FileInfoNative {
            public FileAttributes Attributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
            public uint Volume, SizeHigh, SizeLow, Links, IdHigh, IdLow;
        }
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern SafeFileHandle CreateFile(string path, uint access, FileShare share, IntPtr security,
            uint creation, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfoNative info);
        [DllImport("advapi32.dll")]
        static extern int GetSecurityInfo(SafeFileHandle handle, uint kind, uint fields, IntPtr owner,
            IntPtr group, IntPtr dacl, IntPtr sacl, out IntPtr descriptor);
        [DllImport("advapi32.dll")]
        static extern uint GetSecurityDescriptorLength(IntPtr descriptor);
        [DllImport("kernel32.dll")]
        static extern IntPtr LocalFree(IntPtr memory);
        [DllImport("advapi32.dll")]
        static extern int SetSecurityInfo(SafeFileHandle handle, uint kind, uint fields, IntPtr owner,
            IntPtr group, byte[] dacl, IntPtr sacl);

        static Exception Unexpected(string reason) {
            return new InvalidOperationException("Cannot safely repair ClipPlusData (" + reason + "). Keep the data intact and review it with an administrator.");
        }

        // Pin each object without following links or allowing replacement.
        // MAXIMUM_ALLOWED prevents SetSecurityInfo from propagating a change
        // outside the individually validated handles (including other SIDs).
        static SafeFileHandle Pin(string path, bool directory, List<SafeFileHandle> pinned) {
            // File data may be in use by the running SQLite connection.
            const uint readAclAndAttributes = 0x20080, writeDac = 0x40000;
            var handle = CreateFile(path, directory ? MaximumAllowed : readAclAndAttributes | writeDac, FileShare.ReadWrite, IntPtr.Zero,
                OpenExisting, BackupSemantics | OpenReparsePoint, IntPtr.Zero);
            if (handle.IsInvalid) {
                int error = Marshal.GetLastWin32Error();
                if (directory && (error == 2 || error == 3)) return null;
                throw new Win32Exception(error);
            }
            pinned.Add(handle);
            FileInfoNative info;
            if (!GetFileInformationByHandle(handle, out info)) throw new Win32Exception(Marshal.GetLastWin32Error());
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0 ||
                ((info.Attributes & FileAttributes.Directory) != 0) != directory ||
                (!directory && info.Links != 1)) throw Unexpected("link or wrong object type");
            return handle;
        }

        static RawSecurityDescriptor Read(SafeFileHandle handle) {
            IntPtr sd;
            int error = GetSecurityInfo(handle, FileObject, Owner | Dacl, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out sd);
            if (error != 0) throw new Win32Exception(error);
            try {
                byte[] bytes = new byte[GetSecurityDescriptorLength(sd)];
                Marshal.Copy(sd, bytes, 0, bytes.Length);
                return new RawSecurityDescriptor(bytes, 0);
            } finally { LocalFree(sd); }
        }

        // Return a replacement only for the one extra grant. Preserve ACE
        // order, owner, protection flags and every required access mask.
        static byte[] Inspect(SafeFileHandle handle, string sid, bool directory) {
            var sd = Read(handle);
            var acl = sd.DiscretionaryAcl;
            bool isProtected = (sd.ControlFlags & ControlFlags.DiscretionaryAclProtected) != 0;
            if (acl == null || (sd.Owner.Value != "S-1-5-32-544" && (directory || sd.Owner.Value != sid)) ||
                (directory && !isProtected)) throw Unexpected("unexpected owner or inheritance");
            int remove = -1;
            var seen = new HashSet<string>();
            for (int i = 0; i < acl.Count; i++) {
                var ace = acl[i] as CommonAce;
                if (ace == null || ace.AceType != AceType.AccessAllowed ||
                    (directory ? ace.AceFlags != Propagate : (ace.AceFlags & ~AceFlags.Inherited) != 0)) throw Unexpected("unexpected access entry");
                string id = ace.SecurityIdentifier.Value;
                // Replaced files can carry equivalent direct and inherited
                // System, Administrators and Owner Rights entries. Keep both.
                if ((!seen.Add(id) && (directory || id == sid)) || ace.AccessMask != (id == "S-1-3-4" ? OwnerMask : Full)) throw Unexpected("unexpected access mask or duplicate entry");
                if (id == sid) {
                    if (!directory && (isProtected || !ace.IsInherited)) throw Unexpected("explicit file grant");
                    remove = i;
                }
                else if (id != "S-1-3-4" && id != "S-1-5-18" && id != "S-1-5-32-544") throw Unexpected("unrecognized principal");
            }
            if (!seen.Contains("S-1-3-4") || !seen.Contains("S-1-5-18") || !seen.Contains("S-1-5-32-544")) throw Unexpected("missing protected access entry");
            if (remove < 0) return null;
            acl.RemoveAce(remove);
            byte[] result = new byte[acl.BinaryLength];
            acl.GetBinaryForm(result, 0);
            return result;
        }

        public static bool Check(string root, string sid, bool consent) {
            bool needed = InspectTree(root, sid, consent);
            if (!consent || !needed) return needed;
            // A running app may create a file between enumeration and removal
            // of directory grants. Reopen the sealed tree to catch that file.
            // A crash at either step is also recoverable on the next check.
            if (InspectTree(root, sid, true) && InspectTree(root, sid, false)) throw Unexpected("profile changed during repair");
            return false;
        }

        static bool InspectTree(string root, string sid, bool repair) {
            var handles = new List<SafeFileHandle>();
            try {
                var parent = Pin(root, true, handles);
                if (parent == null) return false;
                bool needed = Inspect(parent, sid, true) != null;
                string profile = Path.Combine(root, sid);
                var child = Pin(profile, true, handles);
                if (child != null) needed |= Inspect(child, sid, true) != null;
                bool unknown = false;
                if (child != null) {
                    foreach (var path in Directory.GetFileSystemEntries(profile)) {
                        if (!Files.Contains(Path.GetFileName(path))) { unknown = true; continue; }
                        needed |= Inspect(Pin(path, false, handles), sid, false) != null;
                    }
                }
                if (!needed) return false;
                if (unknown) throw Unexpected("unrecognized file");
                if (!repair) return true;
                // Remove the source of inheritance first. Recheck each
                // pinned object before writing just its DACL.
                for (int i = 0; i < handles.Count; i++) {
                    var acl = Inspect(handles[i], sid, i < 2);
                    if (acl == null) continue;
                    int error = SetSecurityInfo(handles[i], FileObject, Dacl, IntPtr.Zero, IntPtr.Zero, acl, IntPtr.Zero);
                    if (error != 0) throw new Win32Exception(error);
                }
                for (int i = 0; i < handles.Count; i++)
                    if (Inspect(handles[i], sid, i < 2) != null) throw Unexpected("unconfirmed change");
                return true;
            } finally {
                foreach (var handle in handles) handle.Dispose();
            }
        }
    }
}
