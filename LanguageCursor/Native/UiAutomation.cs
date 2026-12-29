using System.Runtime.InteropServices;

namespace LanguageCursor.Native;

/// <summary>
/// The small part of the UI Automation COM API the app needs. The managed System.Windows.Automation client is not used:
/// it stops at the host window of a WinUI island and doesn't see the controls inside.
/// Only the methods that are called have real signatures; the rest keep the vtable order.
/// </summary>
internal static class UiAutomation
{
    internal const int BoundingRectanglePropertyId = 30001;
    internal const int ControlTypePropertyId = 30003;
    internal const int EditControlTypeId = 50004;

    private static readonly Guid CLSID_CUIAutomation8 = new("E22AD333-B25F-460C-83D0-0581107395C9");

    internal static IUIAutomation Create() =>
        (IUIAutomation)Activator.CreateInstance(Type.GetTypeFromCLSID(CLSID_CUIAutomation8, throwOnError: true)!)!;

    [ComImport, Guid("30CBE57D-D9D0-452A-AB13-7AC5AC4825EE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IUIAutomation
    {
        void CompareElements();
        void CompareRuntimeIds();
        void GetRootElement();
        void ElementFromHandle();
        [PreserveSig] int ElementFromPoint(NativeMethods.POINT point, out IUIAutomationElement? element);
    }

    [ComImport, Guid("D22108AA-8AC5-49A5-837B-37BBB3D7591E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IUIAutomationElement
    {
        void SetFocus();
        void GetRuntimeId();
        void FindFirst();
        void FindAll();
        void FindFirstBuildCache();
        void FindAllBuildCache();
        void BuildUpdatedCache();
        [PreserveSig] int GetCurrentPropertyValue(int propertyId, [MarshalAs(UnmanagedType.Struct)] out object? value);
    }
}
