// SwDeviceCreate holds a module reference for its asynchronous callback.
// Use a native entry point so Windows can resolve it to a loaded module.
// Build from src/Native with MinGW-w64 x64:
// gcc -O2 -shared -nostdlib -Wl,--entry,0 -Wl,--no-insert-timestamp -s -o DeviceCallback.dll DeviceCallback.c
#include <windows.h>

typedef void (CALLBACK *Notify)(HRESULT result, PCWSTR instance);

__declspec(dllexport) void CALLBACK DeviceCreated(HANDLE device, HRESULT result,
                                                  void *context, PCWSTR instance)
{
    (void)device;
    ((Notify)context)(result, instance);
}
