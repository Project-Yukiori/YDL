using System.Text;
using System.Text.Json.Nodes;

static partial class Scene
{
    public static Package CheckShot(Package package)
    {
        var root = Expand(package.Source).ProjectRoot;
        Require(package.Manifest.Mode=="embedded" && root.N("version")==2 && root.N("fps")==30,
            "requires embedded v2 at 30 fps");
        return package;
    }

    public static Package LoadShot(string path) => CheckShot(Package.Open(path));

    // Source covers all paths, IDs, order and dependencies. Each following
    // digest binds one validated entry, including duplicate-content references.
    public static string Revision(Package package)
    {
        var manifest = package.Manifest;
        string[] parts = ["embedded-v2", manifest.SourceSha256, ..manifest.Resources.Select(e=>e.Sha256)];
        return Package.Hash(Encoding.ASCII.GetBytes(string.Join('\n',parts)));
    }

    public static (Package Result,JsonObject Report) Prepare(Package original,string script,CliReport? cli = null,int input = 2)
    {
        var (bytes,report,scriptBytes) = Edit(original.Source,script,cli,input);
        var result = original with {
            Source=bytes,
            Manifest=original.Manifest with {SourceSha256=Package.Hash(bytes)}
        };
        var details = JsonNode.Parse(report)!.AsObject();
        details["revision"] = Revision(original);
        details["nextRevision"] = Revision(result);
        details["capacity"] = System.Text.Json.JsonSerializer.SerializeToNode(new
        {
            before = original.Capacity(),
            after = result.Capacity(),
            scriptBytes
        }, ViewJson);
        return (result,details);
    }
}
