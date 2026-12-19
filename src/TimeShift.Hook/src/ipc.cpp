#include "Ipc.h"
#include "TlsGuard.h"
#include <windows.h>
#include <deque>
#include <string>

struct QueuedMessage
{
    unsigned long seq;
    std::string text;
};

static SRWLOCK g_qLock = SRWLOCK_INIT;
static HANDLE g_qEvent = nullptr;
static HANDLE g_thread = nullptr;
static std::deque<QueuedMessage>* g_queue = nullptr;
static wchar_t g_pipeName[128];
static unsigned long g_nextSeq = 1;
static volatile bool g_stop = false;

static std::string WideToUtf8(const wchar_t* w)
{
    int n = WideCharToMultiByte(CP_UTF8, 0, w, -1, nullptr, 0, nullptr, nullptr);
    if (n <= 1) return std::string();
    std::string s((size_t)(n - 1), '\0');
    WideCharToMultiByte(CP_UTF8, 0, w, -1, &s[0], n - 1, nullptr, nullptr);
    return s;
}

// Sends one message line to the GUI pipe. Returns false when the pipe is unavailable.
static bool SendOnce(const std::string& msg)
{
    TlsGuard guard; // bypass our own file hooks for the pipe client
    HANDLE h = CreateFileW(g_pipeName, GENERIC_WRITE, 0, nullptr, OPEN_EXISTING, 0, nullptr);
    if (h == INVALID_HANDLE_VALUE)
    {
        Sleep(10);
        h = CreateFileW(g_pipeName, GENERIC_WRITE, 0, nullptr, OPEN_EXISTING, 0, nullptr);
    }
    if (h == INVALID_HANDLE_VALUE) return false;
    DWORD written = 0;
    BOOL ok = WriteFile(h, msg.data(), (DWORD)msg.size(), &written, nullptr);
    CloseHandle(h);
    return ok && written == msg.size();
}

static bool TakeFront(QueuedMessage& out)
{
    AcquireSRWLockExclusive(&g_qLock);
    bool has = g_queue && !g_queue->empty();
    if (has) out = g_queue->front();
    ReleaseSRWLockExclusive(&g_qLock);
    return has;
}

// Removes the front message only if it is still the one that was sent (the flush path at
// process exit may run concurrently with the worker thread).
static void RemoveIfFront(unsigned long seq)
{
    AcquireSRWLockExclusive(&g_qLock);
    if (g_queue && !g_queue->empty() && g_queue->front().seq == seq)
    {
        g_queue->pop_front();
    }
    if (g_queue && g_queue->empty() && g_qEvent)
    {
        ResetEvent(g_qEvent);
    }
    ReleaseSRWLockExclusive(&g_qLock);
}

static DWORD WINAPI Worker(LPVOID)
{
    for (;;)
    {
        WaitForSingleObject(g_qEvent, INFINITE);
        if (g_stop) break;
        QueuedMessage m;
        while (TakeFront(m))
        {
            if (g_stop) return 0;
            if (SendOnce(m.text))
            {
                RemoveIfFront(m.seq);
            }
            else
            {
                // GUI not ready yet (or gone): keep the message queued and retry shortly.
                Sleep(20);
            }
        }
    }
    return 0;
}

void Ipc_Start(const wchar_t* pipeFullName)
{
    if (!g_queue) g_queue = new std::deque<QueuedMessage>();
    lstrcpynW(g_pipeName, pipeFullName, 128);
    g_qEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    g_thread = CreateThread(nullptr, 0, Worker, nullptr, 0, nullptr);
}

void Ipc_Enqueue(const wchar_t* wideMessage)
{
    if (!g_queue || !g_qEvent) return;
    std::string s = WideToUtf8(wideMessage);
    if (s.empty()) return;
    AcquireSRWLockExclusive(&g_qLock);
    QueuedMessage m;
    m.seq = g_nextSeq++;
    m.text = s;
    g_queue->push_back(m);
    SetEvent(g_qEvent);
    ReleaseSRWLockExclusive(&g_qLock);
}

void Ipc_Flush(unsigned int timeoutMs)
{
    if (!g_queue || !g_pipeName[0]) return;
    ULONGLONG deadline = GetTickCount64() + timeoutMs;
    QueuedMessage m;
    while (TakeFront(m))
    {
        if (SendOnce(m.text))
        {
            RemoveIfFront(m.seq);
            continue;
        }
        if (GetTickCount64() >= deadline) break;
        Sleep(10);
    }
}
