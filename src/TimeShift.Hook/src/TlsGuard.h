#pragma once
#include <windows.h>

// Per-thread re-entrancy guard. While a guard is active, our own hooks call the
// original functions directly. This prevents recursion when hook code itself uses
// CreateFileW / CloseHandle / NtCreateFile (e.g. the IPC pipe client or logging).
//
// A dynamic TLS slot (TlsAlloc) is used instead of __declspec(thread): static TLS in a
// DLL that is injected with LoadLibrary is not reliably set up for threads that were
// created before the DLL was loaded (e.g. loader worker threads), and touching such a
// variable on those threads causes an access violation.

inline DWORD& TlsGuard_Index()
{
    static DWORD index = TLS_OUT_OF_INDEXES;
    return index;
}

inline void TlsGuard_Init()
{
    if (TlsGuard_Index() == TLS_OUT_OF_INDEXES)
    {
        TlsGuard_Index() = TlsAlloc();
    }
}

inline bool TlsGuardActive()
{
    DWORD index = TlsGuard_Index();
    return index != TLS_OUT_OF_INDEXES && TlsGetValue(index) != nullptr;
}

struct TlsGuard
{
    bool previous;
    DWORD index;

    TlsGuard()
    {
        index = TlsGuard_Index();
        previous = false;
        if (index != TLS_OUT_OF_INDEXES)
        {
            previous = TlsGetValue(index) != nullptr;
            if (!previous) TlsSetValue(index, (LPVOID)1);
        }
    }

    ~TlsGuard()
    {
        if (!previous && index != TLS_OUT_OF_INDEXES)
        {
            TlsSetValue(index, nullptr);
        }
    }
};
