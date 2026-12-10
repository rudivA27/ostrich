namespace Ostrich.Server.Auth;

/// <summary>
/// Ostrich roles. Higher roles include the rights of lower ones, so a page only
/// needs to name the lowest role that may use it.
/// </summary>
public static class Roles
{
    public const string Viewer = "Viewer";
    public const string Analyst = "Analyst";
    public const string RollupEditor = "RollupEditor";
    public const string Engineer = "Engineer";
    public const string Administrator = "Administrator";

    public static readonly string[] All = [Viewer, Analyst, RollupEditor, Engineer, Administrator];

    public static string Label(string role) => role switch
    {
        RollupEditor => "Rollup editor",
        _ => role,
    };

    public static string Describe(string role) => role switch
    {
        Viewer => "Dashboards and reports",
        Analyst => "Viewer, plus SQL and Python data access",
        RollupEditor => "Analyst, plus correcting rollups (audited)",
        Engineer => "Analyst, plus collectors, data sources, tags and deadbands",
        Administrator => "Everything, including users and site settings",
        _ => "",
    };

    /// <summary>The roles a user effectively has, including those implied by higher roles.</summary>
    public static IReadOnlySet<string> Expand(IEnumerable<string> roles)
    {
        var set = new HashSet<string>();
        foreach (var r in roles)
        {
            set.Add(r);
            switch (r)
            {
                case Administrator: set.UnionWith([Engineer, RollupEditor, Analyst, Viewer]); break;
                case Engineer:
                case RollupEditor: set.UnionWith([Analyst, Viewer]); break;
                case Analyst: set.Add(Viewer); break;
            }
        }
        return set;
    }
}
