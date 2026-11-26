namespace HumanDuck;

internal static class WorkspacePaths
{
    internal static string UserData => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HumanDuck-Clean");
}
