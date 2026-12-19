#pragma once

// Asynchronous named-pipe client used by the hook DLL to report file events to the GUI.
// Enqueue never blocks the caller: hooks only append a line; a worker thread sends it.
void Ipc_Start(const wchar_t* pipeFullName);
void Ipc_Enqueue(const wchar_t* wideMessage);

// Best-effort synchronous drain of queued messages, used from DLL_PROCESS_DETACH so that
// events raised right before the target exits (e.g. a file closed just before exit) still
// reach the GUI.
void Ipc_Flush(unsigned int timeoutMs);
