// File event tracking inside the target process.
// NtCreateFile hook : detects newly created files (disposition + pre-existence check),
//                     filters by extension and reports "C|pid|path".
// NtClose hook      : reports "X|pid|path" when a handle to a tracked file is closed,
//                     which tells the GUI to rewrite the NTFS timestamps.
#include "FileTracker.h"
#include "HookConfig.h"
#include "TlsGuard.h"
#include "Ipc.h"
#include "MinHook.h"
#include <windows.h>
#include <stdint.h>
#include <wchar.h>
#include <string>
#include <unordered_map>
#include <unordered_set>

typedef LONG NTSTATUS;
typedef struct _UNICODE_STRING
{
    USHORT Length;
    USHORT MaximumLength;
    PWSTR Buffer;
} UNICODE_STRING, *PUNICODE_STRING;

typedef struct _OBJECT_ATTRIBUTES
{
    ULONG Length;
    HANDLE RootDirectory;
    PUNICODE_STRING ObjectName;
    ULONG Attributes;
    PVOID SecurityDescriptor;
    PVOID SecurityQualityOfService;
} OBJECT_ATTRIBUTES, *POBJECT_ATTRIBUTES;

typedef struct _IO_STATUS_BLOCK
{
    union
    {
        NTSTATUS Status;
        PVOID Pointer;
    };
    ULONG_PTR Information;
} IO_STATUS_BLOCK, *PIO_STATUS_BLOCK;

#define TS_NT_SUCCESS(s) (((NTSTATUS)(s)) >= 0)

// CreateDisposition values (FILE_*)
#define TS_FILE_SUPERSEDE 0
#define TS_FILE_OPEN 1
#define TS_FILE_CREATE 2
#define TS_FILE_OPEN_IF 3
#define TS_FILE_OVERWRITE 4
#define TS_FILE_OVERWRITE_IF 5

#ifndef FILE_DIRECTORY_FILE
#define FILE_DIRECTORY_FILE 0x00000001
#endif

typedef NTSTATUS(NTAPI* NtCreateFile_t)(PHANDLE, ACCESS_MASK, POBJECT_ATTRIBUTES, PIO_STATUS_BLOCK, PLARGE_INTEGER,
    ULONG, ULONG, ULONG, ULONG, PVOID, ULONG);
typedef NTSTATUS(NTAPI* NtClose_t)(HANDLE);

static NtCreateFile_t g_origNtCreateFile = nullptr;
static NtClose_t g_origNtClose = nullptr;

static bool g_trackFiles = false;
static wchar_t g_extFilter[TIMESHIFT_EXTFILTER_MAX];

static SRWLOCK g_lock = SRWLOCK_INIT;
// Tracked open handles -> original-case full path.
static std::unordered_map<HANDLE, std::wstring>* g_handles = nullptr;
// Lower-case paths of files created by the target (with matching extension).
static std::unordered_set<std::wstring>* g_createdPaths = nullptr;

static std::wstring ToLower(const std::wstring& s)
{
    std::wstring r = s;
    if (!r.empty()) CharLowerBuffW(&r[0], (DWORD)r.size());
    return r;
}

static void StripDosPrefix(std::wstring& s)
{
    if (s.size() >= 4 && s.compare(0, 4, L"\\\\?\\") == 0)
    {
        s = s.substr(4);
        if (s.size() >= 4 && _wcsnicmp(s.c_str(), L"UNC\\", 4) == 0)
        {
            s = L"\\\\" + s.substr(4);
        }
    }
}

// Converts "\Device\HarddiskVolume3\dir\file" to "C:\dir\file" using the DOS device map.
static bool DeviceToDos(std::wstring& s)
{
    wchar_t target[1024];
    for (wchar_t drv = L'A'; drv <= L'Z'; ++drv)
    {
        wchar_t dev[3] = {drv, L':', 0};
        if (QueryDosDeviceW(dev, target, 1024) == 0) continue;
        size_t len = wcslen(target);
        if (len == 0) continue;
        if (_wcsnicmp(s.c_str(), target, len) == 0 && (s.size() == len || s[len] == L'\\'))
        {
            s = std::wstring(dev) + s.substr(len);
            return true;
        }
    }
    return false;
}

// Resolves an OBJECT_ATTRIBUTES name to a normal DOS full path (C:\... or \\server\share\...).
static bool ResolveObjectPath(POBJECT_ATTRIBUTES oa, std::wstring& out)
{
    if (!oa || !oa->ObjectName || !oa->ObjectName->Buffer || oa->ObjectName->Length == 0) return false;
    std::wstring s(oa->ObjectName->Buffer, oa->ObjectName->Length / sizeof(wchar_t));
    if (s.empty()) return false;

    if (s.size() >= 4 && s.compare(0, 4, L"\\??\\") == 0)
    {
        s = s.substr(4);
        if (s.size() >= 4 && _wcsnicmp(s.c_str(), L"UNC\\", 4) == 0)
        {
            s = L"\\\\" + s.substr(4);
        }
    }
    else if (s.size() >= 4 && s.compare(0, 4, L"\\\\?\\") == 0)
    {
        StripDosPrefix(s);
    }
    else if (s[0] == L'\\')
    {
        if (_wcsnicmp(s.c_str(), L"\\SystemRoot\\", 12) == 0)
        {
            wchar_t win[MAX_PATH];
            UINT n = GetWindowsDirectoryW(win, MAX_PATH);
            if (n == 0 || n >= MAX_PATH) return false;
            s = std::wstring(win) + s.substr(11);
        }
        else if (!DeviceToDos(s))
        {
            return false; // device path that has no DOS drive mapping
        }
    }
    else
    {
        // Relative name: resolve against RootDirectory or the current directory.
        std::wstring base;
        if (oa->RootDirectory)
        {
            wchar_t buf[1024];
            DWORD n = GetFinalPathNameByHandleW(oa->RootDirectory, buf, 1024, FILE_NAME_NORMALIZED | VOLUME_NAME_DOS);
            if (n == 0 || n >= 1024) return false;
            base.assign(buf, n);
            StripDosPrefix(base);
        }
        else
        {
            wchar_t cwd[MAX_PATH];
            DWORD n = GetCurrentDirectoryW(MAX_PATH, cwd);
            if (n == 0 || n >= MAX_PATH) return false;
            base.assign(cwd, n);
        }
        while (base.size() > 3 && base.back() == L'\\') base.pop_back();
        if (!base.empty() && base.back() != L'\\') base += L'\\';
        s = base + s;
    }

    StripDosPrefix(s);
    if (s.size() < 3) return false;
    bool drivePath = iswalpha(s[0]) && s[1] == L':' && s[2] == L'\\';
    bool uncPath = s[0] == L'\\' && s[1] == L'\\';
    if (!drivePath && !uncPath) return false;
    out = s;
    return true;
}

// Extension filter: "*" or empty matches all; tokens are separated by ';' or ','.
// A token may be ".txt" or "txt" or "*.txt" (case-insensitive).
static bool ExtMatch(const std::wstring& path, const wchar_t* filter)
{
    if (!filter || !*filter) return true;
    std::wstring f(filter);
    if (f == L"*") return true;

    size_t slash = path.find_last_of(L"\\/");
    size_t dot = path.find_last_of(L'.');
    std::wstring ext;
    if (dot != std::wstring::npos && (slash == std::wstring::npos || dot > slash) && dot + 1 < path.size())
    {
        ext = ToLower(path.substr(dot));
    }

    size_t pos = 0;
    while (pos <= f.size())
    {
        size_t sep = f.find_first_of(L";,", pos);
        std::wstring token = ToLower(f.substr(pos, sep == std::wstring::npos ? std::wstring::npos : sep - pos));
        while (!token.empty() && (token.front() == L' ' || token.front() == L'\t')) token.erase(token.begin());
        while (!token.empty() && (token.back() == L' ' || token.back() == L'\t')) token.pop_back();
        if (token == L"*") return true;
        if (token.size() >= 2 && token[0] == L'*' && token[1] == L'.') token = token.substr(1);
        if (token.size() >= 1 && token[0] != L'.') token.insert(token.begin(), L'.');
        if (token.size() > 1 && ext == token) return true;
        if (sep == std::wstring::npos) break;
        pos = sep + 1;
    }
    return false;
}

static void EnqueueEvent(wchar_t kind, const std::wstring& path)
{
    wchar_t prefix[24];
    wsprintfW(prefix, L"%c|%u|", kind, (unsigned)GetCurrentProcessId());
    std::wstring msg = std::wstring(prefix) + path;
    Ipc_Enqueue(msg.c_str());
}

static NTSTATUS NTAPI DetourNtCreateFile(PHANDLE FileHandle, ACCESS_MASK DesiredAccess, POBJECT_ATTRIBUTES ObjectAttributes,
    PIO_STATUS_BLOCK IoStatusBlock, PLARGE_INTEGER AllocationSize, ULONG FileAttributes, ULONG ShareAccess,
    ULONG CreateDisposition, ULONG CreateOptions, PVOID EaBuffer, ULONG EaLength)
{
    if (TlsGuardActive() || !g_trackFiles || !g_origNtCreateFile)
    {
        return g_origNtCreateFile(FileHandle, DesiredAccess, ObjectAttributes, IoStatusBlock, AllocationSize,
            FileAttributes, ShareAccess, CreateDisposition, CreateOptions, EaBuffer, EaLength);
    }

    TlsGuard guard; // our helper calls below must not re-enter this hook
    bool isDirectory = (CreateOptions & FILE_DIRECTORY_FILE) != 0;
    bool mayCreate = !isDirectory && CreateDisposition != TS_FILE_OPEN &&
                     CreateDisposition <= TS_FILE_OVERWRITE_IF;

    std::wstring path;
    bool havePath = false;
    bool existed = true;

    if (mayCreate)
    {
        havePath = ResolveObjectPath(ObjectAttributes, path);
        if (havePath)
        {
            DWORD attrs = GetFileAttributesW(path.c_str());
            existed = attrs != INVALID_FILE_ATTRIBUTES;
        }
    }

    NTSTATUS status = g_origNtCreateFile(FileHandle, DesiredAccess, ObjectAttributes, IoStatusBlock, AllocationSize,
        FileAttributes, ShareAccess, CreateDisposition, CreateOptions, EaBuffer, EaLength);
    if (!TS_NT_SUCCESS(status) || !FileHandle) return status;

    HANDLE h = *FileHandle;
    if (!h || h == INVALID_HANDLE_VALUE || isDirectory) return status;

    if (mayCreate && !existed)
    {
        // A new file was created.
        if (!havePath) havePath = ResolveObjectPath(ObjectAttributes, path);
        if (!havePath) return status;
        if (ExtMatch(path, g_extFilter))
        {
            std::wstring lower = ToLower(path);
            AcquireSRWLockExclusive(&g_lock);
            g_createdPaths->insert(lower);
            (*g_handles)[h] = path;
            ReleaseSRWLockExclusive(&g_lock);
            EnqueueEvent(L'C', path);
        }
    }
    else
    {
        // An existing file was opened. If it was created by this process earlier
        // (e.g. reopened for appending), keep tracking its handles as well.
        if (!havePath) havePath = ResolveObjectPath(ObjectAttributes, path);
        if (!havePath) return status;
        std::wstring lower = ToLower(path);
        bool tracked = false;
        AcquireSRWLockShared(&g_lock);
        tracked = g_createdPaths->find(lower) != g_createdPaths->end();
        ReleaseSRWLockShared(&g_lock);
        if (tracked)
        {
            AcquireSRWLockExclusive(&g_lock);
            (*g_handles)[h] = path;
            ReleaseSRWLockExclusive(&g_lock);
        }
    }
    return status;
}

static NTSTATUS NTAPI DetourNtClose(HANDLE Handle)
{
    if (TlsGuardActive() || !g_trackFiles || !g_origNtClose || Handle == nullptr)
    {
        return g_origNtClose(Handle);
    }

    TlsGuard guard;
    std::wstring path;
    bool tracked = false;
    AcquireSRWLockExclusive(&g_lock);
    auto it = g_handles->find(Handle);
    if (it != g_handles->end())
    {
        path = it->second;
        g_handles->erase(it);
        tracked = true;
    }
    ReleaseSRWLockExclusive(&g_lock);

    NTSTATUS status = g_origNtClose(Handle);
    if (tracked && TS_NT_SUCCESS(status))
    {
        EnqueueEvent(L'X', path);
    }
    return status;
}

static bool AddHook(HMODULE mod, const char* name, LPVOID detour, LPVOID* origOut)
{
    FARPROC p = GetProcAddress(mod, name);
    if (!p) return false;
    LPVOID orig = nullptr;
    if (MH_CreateHook((LPVOID)p, detour, &orig) != MH_OK) return false;
    if (origOut) *origOut = orig;
    if (MH_EnableHook((LPVOID)p) != MH_OK) return false;
    return true;
}

bool FileTracker_Install(const TimeShiftHookConfig* cfg)
{
    if (!cfg) return false;
    if ((cfg->flags & TIMESHIFT_FLAG_TRACK_FILES) == 0) return true;

    lstrcpynW(g_extFilter, cfg->extFilter, TIMESHIFT_EXTFILTER_MAX);
    if (!g_handles) g_handles = new std::unordered_map<HANDLE, std::wstring>();
    if (!g_createdPaths) g_createdPaths = new std::unordered_set<std::wstring>();

    HMODULE ntdll = GetModuleHandleW(L"ntdll.dll");
    if (!ntdll) return false;
    if (!AddHook(ntdll, "NtCreateFile", (LPVOID)DetourNtCreateFile, (LPVOID*)&g_origNtCreateFile)) return false;
    if (!AddHook(ntdll, "NtClose", (LPVOID)DetourNtClose, (LPVOID*)&g_origNtClose)) return false;

    g_trackFiles = true;
    return true;
}
