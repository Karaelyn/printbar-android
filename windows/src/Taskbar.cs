using System;
using System.Drawing;
using System.Reflection;
using Microsoft.Win32;

namespace PrintBar
{
    public class SlotInfo
    {
        public IntPtr Taskbar;
        public Rectangle TaskbarRect;   // pixels physiques
        public Rectangle Slot;          // zone libre entre météo et Démarrer
        public float Scale = 1f;
        public bool Visible;            // barre des tâches visible (pas masquée auto / pas de plein écran)
        public bool LightTheme;
        public string Reason = "";
    }

    /// Repère la zone libre entre le bouton Widgets (météo) et le bouton Démarrer via UI Automation.
    public static class TaskbarLocator
    {
        public static SlotInfo Locate()
        {
            var info = new SlotInfo { LightTheme = IsLightTheme() };
            IntPtr tb = Native.FindWindow("Shell_TrayWnd", null);
            info.Taskbar = tb;
            if (tb == IntPtr.Zero) { info.Reason = "Barre des tâches introuvable"; return info; }

            Native.GetWindowRect(tb, out var r);
            info.TaskbarRect = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
            uint dpi = Native.GetDpiForWindow(tb);
            info.Scale = dpi > 0 ? dpi / 96f : 1f;

            // barre masquée automatiquement ?
            var mi = new Native.MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Native.MONITORINFO>() };
            Native.GetMonitorInfo(Native.MonitorFromWindow(tb, Native.MONITOR_DEFAULTTONEAREST), ref mi);
            var mon = Rectangle.FromLTRB(mi.rcMonitor.Left, mi.rcMonitor.Top, mi.rcMonitor.Right, mi.rcMonitor.Bottom);
            var vis = Rectangle.Intersect(mon, info.TaskbarRect);
            if (vis.Height < info.TaskbarRect.Height * 0.6) { info.Reason = "Barre des tâches masquée"; return info; }

            // application en plein écran (jeu, vidéo, présentation) : état fourni par Windows
            try
            {
                if (Native.SHQueryUserNotificationState(out int qs) == 0 && (qs == 2 || qs == 3 || qs == 4))
                { info.Reason = "Application plein écran"; return info; }
            }
            catch { }

            Rectangle start = Rectangle.Empty, widgets = Rectangle.Empty;
            try
            {
                var root = Uia.FromHandle(tb);
                start = Bounds(root, "StartButton");
                widgets = Bounds(root, "WidgetsButton");
            }
            catch (Exception e) { info.Reason = "UI Automation : " + e.Message; return info; }

            if (start.IsEmpty) { info.Reason = "Bouton Démarrer introuvable"; return info; }

            int margin = (int)(6 * info.Scale);
            int left = (!widgets.IsEmpty && widgets.Right <= start.Left) ? widgets.Right : info.TaskbarRect.Left;
            int right = start.Left;
            left += margin; right -= margin;

            if (right - left < 70 * info.Scale)
            {
                info.Reason = "Pas assez de place à gauche de Démarrer (barre des tâches alignée à gauche ?)";
                return info;
            }

            info.Slot = new Rectangle(left, info.TaskbarRect.Top, right - left, info.TaskbarRect.Height);
            info.Visible = true;
            return info;
        }

        static Rectangle Bounds(object root, string automationId) => Uia.Bounds(root, automationId);

        static bool IsLightTheme()
        {
            try
            {
                using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
                return k?.GetValue("SystemUsesLightTheme") is int v && v == 1;
            }
            catch { return false; }
        }
    }
}

namespace PrintBar
{
    /// Accès à UI Automation (assemblies WPF du .NET Framework) par réflexion.
    internal static class Uia
    {
        static bool ready;
        static MethodInfo fromHandle, findFirst;
        static object idProp, scopeDesc;
        static ConstructorInfo condCtor;
        static PropertyInfo currentProp, rectProp;
        static readonly System.Collections.Generic.Dictionary<string, object> conds = new System.Collections.Generic.Dictionary<string, object>();

        static void Init()
        {
            if (ready) return;
            const string sfx = ", Version=4.0.0.0, Culture=neutral, PublicKeyToken=31bf3856ad364e35";
            var client = Assembly.Load("UIAutomationClient" + sfx);
            var types = Assembly.Load("UIAutomationTypes" + sfx);
            var ae = client.GetType("System.Windows.Automation.AutomationElement", true);
            var scopeT = types.GetType("System.Windows.Automation.TreeScope", true);
            var condT = client.GetType("System.Windows.Automation.Condition", true);
            var pcT = client.GetType("System.Windows.Automation.PropertyCondition", true);
            fromHandle = ae.GetMethod("FromHandle", new[] { typeof(IntPtr) });
            idProp = ae.GetField("AutomationIdProperty").GetValue(null);
            scopeDesc = Enum.ToObject(scopeT, 4); // TreeScope.Descendants
            condCtor = pcT.GetConstructor(new[] { idProp.GetType(), typeof(object) });
            findFirst = ae.GetMethod("FindFirst", new[] { scopeT, condT });
            currentProp = ae.GetProperty("Current");
            rectProp = currentProp.PropertyType.GetProperty("BoundingRectangle");
            ready = true;
        }

        public static object FromHandle(IntPtr h)
        {
            Init();
            try { return fromHandle.Invoke(null, new object[] { h }); }
            catch (TargetInvocationException e) { throw e.InnerException ?? e; }
        }

        public static Rectangle Bounds(object root, string id)
        {
            Init();
            if (!conds.TryGetValue(id, out var cond)) conds[id] = cond = condCtor.Invoke(new[] { idProp, (object)id });
            object el;
            try { el = findFirst.Invoke(root, new[] { scopeDesc, cond }); }
            catch (TargetInvocationException e) { throw e.InnerException ?? e; }
            if (el == null) return Rectangle.Empty;
            var cur = currentProp.GetValue(el, null);
            var r = rectProp.GetValue(cur, null);
            var t = r.GetType();
            double x = (double)t.GetProperty("X").GetValue(r, null), y = (double)t.GetProperty("Y").GetValue(r, null);
            double w = (double)t.GetProperty("Width").GetValue(r, null), hh = (double)t.GetProperty("Height").GetValue(r, null);
            if (double.IsInfinity(x) || double.IsNaN(x) || w <= 0 || double.IsInfinity(w)) return Rectangle.Empty;
            return new Rectangle((int)x, (int)y, (int)w, (int)hh);
        }
    }
}
