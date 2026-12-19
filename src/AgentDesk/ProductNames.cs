internal static class ProductNames
{
    internal const string Name = "并肩桌面";
    internal const string Login = Name + "登录";
    internal const string Settings = Name + "设置";
    internal const string Command = "DeskTandem";
    internal const string CommandFile = Command + ".exe";
    internal const string SettingsFile = Command + ".Settings.exe";
    internal const string InUse = @"Local\DeskTandem.InUse.v1";
    internal static string Version => typeof(ProductNames).Assembly.GetName().Version!.ToString(3);
}
