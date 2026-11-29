using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Dubluri.Platform.Windows;

/// <summary>
/// O singura instanta a aplicatiei pe sesiunea utilizatorului. Doua instante simultane ar folosi
/// acelasi cache de hash-uri si acelasi fisier de setari (si ar putea lucra pe aceleasi fisiere).
/// Zavorul e un mutex numit: Windows il elibereaza singur cand procesul se inchide, chiar si la crash.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class SingleInstance : IDisposable
{
    public const string MutexName = @"Local\Dubluri.KeepOne.SingleInstance";

    private readonly Mutex? _mutex;

    private SingleInstance(Mutex? mutex) => _mutex = mutex;

    /// <summary>
    /// Incearca sa ia zavorul. waitMs &gt; 0: asteapta eliberarea (repornirea ca administrator, cand
    /// instanta veche inca se inchide). null = ruleaza deja alta instanta.
    /// </summary>
    public static SingleInstance? TryAcquire(int waitMs = 0, string name = MutexName)
    {
        Mutex mutex;
        try
        {
            mutex = new Mutex(initiallyOwned: false, name);
        }
        catch (UnauthorizedAccessException)
        {
            // mutexul exista si apartine unei instante pornite ca administrator: deci ruleaza deja
            return null;
        }

        try
        {
            if (mutex.WaitOne(waitMs)) return new SingleInstance(mutex);
        }
        catch (AbandonedMutexException)
        {
            // instanta anterioara s-a inchis brusc: zavorul e acum al nostru
            return new SingleInstance(mutex);
        }
        mutex.Dispose();
        return null;
    }

    /// <summary>Aduce in fata fereastra instantei deja pornite. false daca nu a gasit-o.</summary>
    public static bool ActivateExisting()
    {
        using var current = Process.GetCurrentProcess();
        foreach (var p in Process.GetProcessesByName(current.ProcessName))
        {
            using (p)
            {
                if (p.Id == current.Id) continue;
                IntPtr hwnd = p.MainWindowHandle;
                if (hwnd == IntPtr.Zero) continue;
                if (IsIconic(hwnd)) ShowWindow(hwnd, SW_RESTORE);
                SetForegroundWindow(hwnd);
                return true;
            }
        }
        return false;
    }

    public static void ShowAlreadyRunning() =>
        MessageBoxW(IntPtr.Zero, "KeepOne rulează deja. Folosește fereastra deschisă (verifică bara de activități).",
                    "KeepOne", MB_OK | MB_ICONINFORMATION);

    public void Dispose()
    {
        if (_mutex == null) return;
        try { _mutex.ReleaseMutex(); } catch (ApplicationException) { /* deja eliberat */ }
        _mutex.Dispose();
    }

    private const int SW_RESTORE = 9;
    private const uint MB_OK = 0x0, MB_ICONINFORMATION = 0x40;

    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int cmd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);
}
