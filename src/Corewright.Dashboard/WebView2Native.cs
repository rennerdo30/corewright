using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Corewright.Dashboard;

/// <summary>
/// Minimal, NativeAOT-safe direct COM interop for WebView2Loader.dll.
/// All interface IIDs and 0-based vtable slot indices are verified directly against WebView2.h (SDK 1.0.4314.35).
/// Zero WinForms, zero WPF, zero runtime COM wrappers.
/// </summary>
internal static unsafe partial class WebView2Native
{
    public const int S_OK = 0;
    public const int E_NOINTERFACE = unchecked((int)0x80004002);

    // Interface IIDs (from WebView2.h).
    public static readonly Guid IID_IUnknown = new("00000000-0000-0000-C000-000000000046");
    public static readonly Guid IID_EnvOptions = new("2fde08a8-1e9a-4766-8c05-95a9ceb9d1c5");
    public static readonly Guid IID_EnvOptions6 = new("57d29cc3-c84f-42a0-b0e2-effbd5e179de");
    public static readonly Guid IID_Controller2 = new("c979903e-d4ca-4228-92eb-47ee3fa96eab");
    public static readonly Guid IID_WebView2_3 = new("A0D6DF20-3B92-416D-AA0C-437A9C727857");
    public static readonly Guid IID_WebView2_13 = new("f75f09a8-667e-4983-88d6-c8773f315e84");
    public static readonly Guid IID_WebView2_19 = new("6921f954-79b0-437f-a997-c85811897c68");
    public static readonly Guid IID_Settings9 = new("0528a73b-e92d-49f4-927a-e547dddaa37d");
    public static readonly Guid IID_EnvCompleted = new("4e8a3389-c9d8-4bd2-b6b5-124fee6cc14d");
    public static readonly Guid IID_CtrlCompleted = new("6c4819f3-c9b7-4260-8127-c9f5bde7f68c");
    public static readonly Guid IID_WebMessageHandler = new("57213f19-00e6-49fa-8e07-898ea01ecbd2");
    public static readonly Guid IID_NavCompletedHandler = new("d33a35bf-1c49-4f98-93ab-006e0533fe1c");
    public static readonly Guid IID_WebResourceHandler = new("ab00b74c-15f1-4646-80e8-e76341d25d71");

    [StructLayout(LayoutKind.Sequential)]
    public struct CoreWebView2Color { public byte A, R, G, B; }

    public const int PreferredColorSchemeAuto = 0, PreferredColorSchemeLight = 1, PreferredColorSchemeDark = 2;
    public const int MemoryUsageNormal = 0, MemoryUsageLow = 1;
    public const int ResourceContextAll = 0;
    public const int MoveFocusProgrammatic = 0;

    [LibraryImport("WebView2Loader.dll", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int CreateCoreWebView2EnvironmentWithOptions(
        string? browserExecutableFolder,
        string? userDataFolder,
        nint environmentOptions,
        nint environmentCreatedHandler);

    // ---- IUnknown helpers ----------------------------------------------------------------------

    public static int QueryInterface(nint obj, in Guid iid, out nint result)
    {
        result = 0;
        if (obj == 0) return E_NOINTERFACE;
        var vt = *(nint**)obj;
        fixed (Guid* pIid = &iid)
        fixed (nint* pRes = &result)
            return ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)vt[0])(obj, pIid, pRes);
    }

    public static uint AddRef(nint obj)
    {
        if (obj == 0) return 0;
        var vt = *(nint**)obj;
        return ((delegate* unmanaged[Stdcall]<nint, uint>)vt[1])(obj);
    }

    public static uint Release(nint obj)
    {
        if (obj == 0) return 0;
        var vt = *(nint**)obj;
        return ((delegate* unmanaged[Stdcall]<nint, uint>)vt[2])(obj);
    }

    // ---- ICoreWebView2Environment (slots 3, 4) -------------------------------------------------

    public static int Env_CreateController(nint env, nint hwnd, nint handler)
    {
        var vt = *(nint**)env;
        return ((delegate* unmanaged[Stdcall]<nint, nint, nint, int>)vt[3])(env, hwnd, handler);
    }

    public static int Env_CreateWebResourceResponse(nint env, nint stream, int statusCode, string reasonPhrase, string headers, out nint response)
    {
        response = 0;
        var vt = *(nint**)env;
        fixed (char* pReason = reasonPhrase)
        fixed (char* pHeaders = headers)
        fixed (nint* pResp = &response)
            return ((delegate* unmanaged[Stdcall]<nint, nint, int, char*, char*, nint*, int>)vt[4])(env, stream, statusCode, pReason, pHeaders, pResp);
    }

    // ---- ICoreWebView2Controller / Controller2 (slots 4, 6, 12, 23, 24, 25, 27) ----------------

    public static int Ctrl_PutIsVisible(nint ctrl, bool visible)
    {
        var vt = *(nint**)ctrl;
        return ((delegate* unmanaged[Stdcall]<nint, int, int>)vt[4])(ctrl, visible ? 1 : 0);
    }

    public static int Ctrl_PutBounds(nint ctrl, Win32.RECT bounds)
    {
        var vt = *(nint**)ctrl;
        return ((delegate* unmanaged[Stdcall]<nint, Win32.RECT, int>)vt[6])(ctrl, bounds);
    }

    public static int Ctrl_MoveFocus(nint ctrl, int reason)
    {
        var vt = *(nint**)ctrl;
        return ((delegate* unmanaged[Stdcall]<nint, int, int>)vt[12])(ctrl, reason);
    }

    public static int Ctrl_NotifyParentWindowPositionChanged(nint ctrl)
    {
        var vt = *(nint**)ctrl;
        return ((delegate* unmanaged[Stdcall]<nint, int>)vt[23])(ctrl);
    }

    public static int Ctrl_Close(nint ctrl)
    {
        var vt = *(nint**)ctrl;
        return ((delegate* unmanaged[Stdcall]<nint, int>)vt[24])(ctrl);
    }

    public static int Ctrl_GetCoreWebView2(nint ctrl, out nint webview)
    {
        webview = 0;
        var vt = *(nint**)ctrl;
        fixed (nint* p = &webview)
            return ((delegate* unmanaged[Stdcall]<nint, nint*, int>)vt[25])(ctrl, p);
    }

    public static int Ctrl2_PutDefaultBackgroundColor(nint ctrl2, CoreWebView2Color color)
    {
        var vt = *(nint**)ctrl2;
        return ((delegate* unmanaged[Stdcall]<nint, CoreWebView2Color, int>)vt[27])(ctrl2, color);
    }

    // ---- ICoreWebView2 / _3 / _13 / _19 --------------------------------------------------------

    public static int Wv_GetSettings(nint wv, out nint settings)
    {
        settings = 0;
        var vt = *(nint**)wv;
        fixed (nint* p = &settings)
            return ((delegate* unmanaged[Stdcall]<nint, nint*, int>)vt[3])(wv, p);
    }

    public static int Wv_Navigate(nint wv, string uri)
    {
        var vt = *(nint**)wv;
        fixed (char* p = uri)
            return ((delegate* unmanaged[Stdcall]<nint, char*, int>)vt[5])(wv, p);
    }

    public static int Wv_NavigateToString(nint wv, string html)
    {
        var vt = *(nint**)wv;
        fixed (char* p = html)
            return ((delegate* unmanaged[Stdcall]<nint, char*, int>)vt[6])(wv, p);
    }

    public static int Wv_AddNavigationCompleted(nint wv, nint handler, out long token)
    {
        token = 0;
        var vt = *(nint**)wv;
        fixed (long* p = &token)
            return ((delegate* unmanaged[Stdcall]<nint, nint, long*, int>)vt[15])(wv, handler, p);
    }

    public static int Wv_AddScriptToExecuteOnDocumentCreated(nint wv, string script, nint handler)
    {
        var vt = *(nint**)wv;
        fixed (char* p = script)
            return ((delegate* unmanaged[Stdcall]<nint, char*, nint, int>)vt[27])(wv, p, handler);
    }

    public static int Wv_PostWebMessageAsJson(nint wv, string json)
    {
        var vt = *(nint**)wv;
        fixed (char* p = json)
            return ((delegate* unmanaged[Stdcall]<nint, char*, int>)vt[32])(wv, p);
    }

    public static int Wv_AddWebMessageReceived(nint wv, nint handler, out long token)
    {
        token = 0;
        var vt = *(nint**)wv;
        fixed (long* p = &token)
            return ((delegate* unmanaged[Stdcall]<nint, nint, long*, int>)vt[34])(wv, handler, p);
    }

    public static int Wv_AddWebResourceRequested(nint wv, nint handler, out long token)
    {
        token = 0;
        var vt = *(nint**)wv;
        fixed (long* p = &token)
            return ((delegate* unmanaged[Stdcall]<nint, nint, long*, int>)vt[55])(wv, handler, p);
    }

    public static int Wv_AddWebResourceRequestedFilter(nint wv, string uri, int context)
    {
        var vt = *(nint**)wv;
        fixed (char* p = uri)
            return ((delegate* unmanaged[Stdcall]<nint, char*, int, int>)vt[57])(wv, p, context);
    }

    public static int Wv3_TrySuspend(nint wv3, nint handler)
    {
        var vt = *(nint**)wv3;
        return ((delegate* unmanaged[Stdcall]<nint, nint, int>)vt[68])(wv3, handler);
    }

    public static int Wv3_Resume(nint wv3)
    {
        var vt = *(nint**)wv3;
        return ((delegate* unmanaged[Stdcall]<nint, int>)vt[69])(wv3);
    }

    public static int Wv13_GetProfile(nint wv13, out nint profile)
    {
        profile = 0;
        var vt = *(nint**)wv13;
        fixed (nint* p = &profile)
            return ((delegate* unmanaged[Stdcall]<nint, nint*, int>)vt[105])(wv13, p);
    }

    public static int Wv19_PutMemoryUsageTargetLevel(nint wv19, int level)
    {
        var vt = *(nint**)wv19;
        return ((delegate* unmanaged[Stdcall]<nint, int, int>)vt[120])(wv19, level);
    }

    public static int Profile_PutPreferredColorScheme(nint profile, int scheme)
    {
        var vt = *(nint**)profile;
        return ((delegate* unmanaged[Stdcall]<nint, int, int>)vt[9])(profile, scheme);
    }

    // ---- ICoreWebView2Settings / Settings9 -----------------------------------------------------

    public static int Settings_PutIsStatusBarEnabled(nint s, bool v) => ((delegate* unmanaged[Stdcall]<nint, int, int>)(*(nint**)s)[10])(s, v ? 1 : 0);
    public static int Settings_PutAreDevToolsEnabled(nint s, bool v) => ((delegate* unmanaged[Stdcall]<nint, int, int>)(*(nint**)s)[12])(s, v ? 1 : 0);
    public static int Settings_PutAreDefaultContextMenusEnabled(nint s, bool v) => ((delegate* unmanaged[Stdcall]<nint, int, int>)(*(nint**)s)[14])(s, v ? 1 : 0);
    public static int Settings_PutIsZoomControlEnabled(nint s, bool v) => ((delegate* unmanaged[Stdcall]<nint, int, int>)(*(nint**)s)[18])(s, v ? 1 : 0);
    public static int Settings9_PutIsNonClientRegionSupportEnabled(nint s9, bool v) => ((delegate* unmanaged[Stdcall]<nint, int, int>)(*(nint**)s9)[38])(s9, v ? 1 : 0);

    // ---- Event args & deferral -----------------------------------------------------------------

    public static string? MsgArgs_GetSource(nint args)
    {
        nint p = 0;
        if (((delegate* unmanaged[Stdcall]<nint, nint*, int>)(*(nint**)args)[3])(args, &p) != S_OK || p == 0) return null;
        try { return Marshal.PtrToStringUni(p); } finally { Marshal.FreeCoTaskMem(p); }
    }

    public static string? MsgArgs_GetWebMessageAsJson(nint args)
    {
        nint p = 0;
        if (((delegate* unmanaged[Stdcall]<nint, nint*, int>)(*(nint**)args)[4])(args, &p) != S_OK || p == 0) return null;
        try { return Marshal.PtrToStringUni(p); } finally { Marshal.FreeCoTaskMem(p); }
    }

    public static string? ResArgs_GetUri(nint args)
    {
        nint req = 0;
        if (((delegate* unmanaged[Stdcall]<nint, nint*, int>)(*(nint**)args)[3])(args, &req) != S_OK || req == 0) return null;
        try
        {
            nint p = 0;
            if (((delegate* unmanaged[Stdcall]<nint, nint*, int>)(*(nint**)req)[3])(req, &p) != S_OK || p == 0) return null;
            try { return Marshal.PtrToStringUni(p); } finally { Marshal.FreeCoTaskMem(p); }
        }
        finally { Release(req); }
    }

    public static int ResArgs_PutResponse(nint args, nint response) =>
        ((delegate* unmanaged[Stdcall]<nint, nint, int>)(*(nint**)args)[5])(args, response);

    public static int ResArgs_GetDeferral(nint args, out nint deferral)
    {
        deferral = 0;
        fixed (nint* p = &deferral)
            return ((delegate* unmanaged[Stdcall]<nint, nint*, int>)(*(nint**)args)[6])(args, p);
    }

    public static int Deferral_Complete(nint deferral) =>
        ((delegate* unmanaged[Stdcall]<nint, int>)(*(nint**)deferral)[3])(deferral);

    // ---- Native COM callback objects (pinned static vtables, zero runtime COM overhead) --------

    /// <summary>
    /// Implements ICoreWebView2EnvironmentOptions + ICoreWebView2EnvironmentOptions6 with dual vtables
    /// so Chromium starts lean (no extensions, no background networking, no SSO/translate/PDF OOUI).
    /// </summary>
    internal sealed class EnvOptionsCom
    {
        private static readonly nint* Vtbl1 = BuildVtbl1();
        private static readonly nint* Vtbl6 = BuildVtbl6();
        private readonly nint _mem;
        private static string _args = "";

        // Layout: [0]=Vtbl1*, [1]=Vtbl6*, [2]=RefCount
        public EnvOptionsCom(string browserArgs)
        {
            _args = browserArgs;
            _mem = (nint)NativeMemory.AllocZeroed(3, (nuint)sizeof(nint));
            ((nint*)_mem)[0] = (nint)Vtbl1;
            ((nint*)_mem)[1] = (nint)Vtbl6;
            ((int*)((nint*)_mem + 2))[0] = 1;
        }

        public nint Pointer => _mem;

        private static nint* BuildVtbl1()
        {
            var vt = (nint*)NativeMemory.Alloc(11, (nuint)sizeof(nint));
            vt[0] = (nint)(delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)&Qi1;
            vt[1] = (nint)(delegate* unmanaged[Stdcall]<nint, uint>)&AddRef1;
            vt[2] = (nint)(delegate* unmanaged[Stdcall]<nint, uint>)&Release1;
            vt[3] = (nint)(delegate* unmanaged[Stdcall]<nint, nint*, int>)&GetArgs;
            vt[4] = (nint)(delegate* unmanaged[Stdcall]<nint, nint, int>)&PutStub;
            vt[5] = (nint)(delegate* unmanaged[Stdcall]<nint, nint*, int>)&GetNullStr;
            vt[6] = (nint)(delegate* unmanaged[Stdcall]<nint, nint, int>)&PutStub;
            vt[7] = (nint)(delegate* unmanaged[Stdcall]<nint, nint*, int>)&GetTargetVer;
            vt[8] = (nint)(delegate* unmanaged[Stdcall]<nint, nint, int>)&PutStub;
            vt[9] = (nint)(delegate* unmanaged[Stdcall]<nint, int*, int>)&GetFalse;
            vt[10] = (nint)(delegate* unmanaged[Stdcall]<nint, int, int>)&PutIntStub;
            return vt;
        }

        private static nint* BuildVtbl6()
        {
            var vt = (nint*)NativeMemory.Alloc(5, (nuint)sizeof(nint));
            vt[0] = (nint)(delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)&Qi6;
            vt[1] = (nint)(delegate* unmanaged[Stdcall]<nint, uint>)&AddRef6;
            vt[2] = (nint)(delegate* unmanaged[Stdcall]<nint, uint>)&Release6;
            vt[3] = (nint)(delegate* unmanaged[Stdcall]<nint, int*, int>)&GetFalse;
            vt[4] = (nint)(delegate* unmanaged[Stdcall]<nint, int, int>)&PutIntStub;
            return vt;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int Qi1(nint self, Guid* iid, nint* ppv) => QiCommon(self, iid, ppv);

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int Qi6(nint self, Guid* iid, nint* ppv) => QiCommon(self - sizeof(nint), iid, ppv);

        private static uint AddRefImpl(nint basePtr) => (uint)Interlocked.Increment(ref ((int*)((nint*)basePtr + 2))[0]);

        private static uint ReleaseImpl(nint basePtr)
        {
            int c = Interlocked.Decrement(ref ((int*)((nint*)basePtr + 2))[0]);
            if (c <= 0) NativeMemory.Free((void*)basePtr);
            return (uint)Math.Max(0, c);
        }

        private static int QiCommon(nint basePtr, Guid* iid, nint* ppv)
        {
            if (ppv == null) return unchecked((int)0x80004003);
            Guid g = *iid;
            if (g == IID_IUnknown || g == IID_EnvOptions) { *ppv = basePtr; AddRefImpl(basePtr); return S_OK; }
            if (g == IID_EnvOptions6) { *ppv = basePtr + sizeof(nint); AddRefImpl(basePtr); return S_OK; }
            *ppv = 0;
            return E_NOINTERFACE;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static uint AddRef1(nint self) => AddRefImpl(self);

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static uint Release1(nint self) => ReleaseImpl(self);

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static uint AddRef6(nint self) => AddRefImpl(self - sizeof(nint));

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static uint Release6(nint self) => ReleaseImpl(self - sizeof(nint));

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int GetArgs(nint self, nint* value) { *value = Marshal.StringToCoTaskMemUni(_args); return S_OK; }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int GetNullStr(nint self, nint* value) { *value = 0; return S_OK; }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int GetTargetVer(nint self, nint* value) { *value = Marshal.StringToCoTaskMemUni("110.0.1587.41"); return S_OK; }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int GetFalse(nint self, int* value) { *value = 0; return S_OK; }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int PutStub(nint self, nint _) => S_OK;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int PutIntStub(nint self, int _) => S_OK;
    }

    /// <summary>Generic single-Invoke COM handler (4 vtable slots: QI, AddRef, Release, Invoke(int/nint, nint)).</summary>
    internal struct ComHandler
    {
        public nint Vtbl;
        public int RefCount;
        public Guid Iid;
        public nint CallbackId;

        private static readonly nint* VtblIntPtr = BuildIntPtrVtbl();
        private static readonly nint* VtblPtrPtr = BuildPtrPtrVtbl();

        public static Action<int, nint>? OnEnvCompleted;
        public static Action<int, nint>? OnCtrlCompleted;
        public static Action<nint, nint>? OnWebMessage;
        public static Action<nint, nint>? OnNavCompleted;
        public static Action<nint, nint>? OnWebResource;

        public static nint CreateIntPtr(Guid iid, int id)
        {
            var p = (ComHandler*)NativeMemory.AllocZeroed(1, (nuint)sizeof(ComHandler));
            p->Vtbl = (nint)VtblIntPtr;
            p->RefCount = 1;
            p->Iid = iid;
            p->CallbackId = id;
            return (nint)p;
        }

        public static nint CreatePtrPtr(Guid iid, int id)
        {
            var p = (ComHandler*)NativeMemory.AllocZeroed(1, (nuint)sizeof(ComHandler));
            p->Vtbl = (nint)VtblPtrPtr;
            p->RefCount = 1;
            p->Iid = iid;
            p->CallbackId = id;
            return (nint)p;
        }

        private static nint* BuildIntPtrVtbl()
        {
            var vt = (nint*)NativeMemory.Alloc(4, (nuint)sizeof(nint));
            vt[0] = (nint)(delegate* unmanaged[Stdcall]<ComHandler*, Guid*, nint*, int>)&Qi;
            vt[1] = (nint)(delegate* unmanaged[Stdcall]<ComHandler*, uint>)&AddRefH;
            vt[2] = (nint)(delegate* unmanaged[Stdcall]<ComHandler*, uint>)&ReleaseH;
            vt[3] = (nint)(delegate* unmanaged[Stdcall]<ComHandler*, int, nint, int>)&InvokeIntPtr;
            return vt;
        }

        private static nint* BuildPtrPtrVtbl()
        {
            var vt = (nint*)NativeMemory.Alloc(4, (nuint)sizeof(nint));
            vt[0] = (nint)(delegate* unmanaged[Stdcall]<ComHandler*, Guid*, nint*, int>)&Qi;
            vt[1] = (nint)(delegate* unmanaged[Stdcall]<ComHandler*, uint>)&AddRefH;
            vt[2] = (nint)(delegate* unmanaged[Stdcall]<ComHandler*, uint>)&ReleaseH;
            vt[3] = (nint)(delegate* unmanaged[Stdcall]<ComHandler*, nint, nint, int>)&InvokePtrPtr;
            return vt;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int Qi(ComHandler* self, Guid* iid, nint* ppv)
        {
            if (ppv == null) return unchecked((int)0x80004003);
            if (*iid == IID_IUnknown || *iid == self->Iid)
            {
                *ppv = (nint)self;
                Interlocked.Increment(ref self->RefCount);
                return S_OK;
            }
            *ppv = 0;
            return E_NOINTERFACE;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static uint AddRefH(ComHandler* self) => (uint)Interlocked.Increment(ref self->RefCount);

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static uint ReleaseH(ComHandler* self)
        {
            int c = Interlocked.Decrement(ref self->RefCount);
            if (c <= 0) NativeMemory.Free(self);
            return (uint)Math.Max(0, c);
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int InvokeIntPtr(ComHandler* self, int hr, nint arg)
        {
            try
            {
                if (self->CallbackId == 1) OnEnvCompleted?.Invoke(hr, arg);
                else if (self->CallbackId == 2) OnCtrlCompleted?.Invoke(hr, arg);
            }
            catch { }
            return S_OK;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int InvokePtrPtr(ComHandler* self, nint sender, nint args)
        {
            try
            {
                switch (self->CallbackId)
                {
                    case 3: OnWebMessage?.Invoke(sender, args); break;
                    case 4: OnNavCompleted?.Invoke(sender, args); break;
                    case 5: OnWebResource?.Invoke(sender, args); break;
                }
            }
            catch { }
            return S_OK;
        }
    }
}
