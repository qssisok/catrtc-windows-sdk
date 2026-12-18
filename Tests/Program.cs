using System;
using System.Runtime.InteropServices;
using Keke.CatRTC.Net.Tests;

var native = NativeLibrary.Load("catrtc_ffi", typeof(Program).Assembly, null);
try {
    NativeLibrary.GetExport(native, "catrtc_engine_create");
    await CatRtcNetSpecTests.RunAllSelfChecksAsync();
} finally {
    NativeLibrary.Free(native);
}
