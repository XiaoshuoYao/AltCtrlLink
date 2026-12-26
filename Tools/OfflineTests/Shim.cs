// Stand-in for Runtime/AltCtrlLog.cs, which is the only file the Protocol/Schema/Data layers
// pull in that touches UnityEngine. Nothing under test asserts on log output.
namespace AltCtrl.Link
{
    public static class AltCtrlLog
    {
        public static bool VerboseEnabled;
        public static void Info(string m) { System.Console.WriteLine("[info] " + m); }
        public static void Warn(string m) { System.Console.WriteLine("[warn] " + m); }
        public static void Error(string m) { System.Console.WriteLine("[error] " + m); }
        public static void Verbose(string m) { }
        public static void WarnThrottled(string k, string m, double s = 5.0) { }
        public static void ResetThrottles() { }
    }
}
