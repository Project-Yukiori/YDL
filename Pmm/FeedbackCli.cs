using System.Text.Json;
using Yukiori.Application;
using static Workspace;
using static Template;

static class FeedbackCli
{
    const string Protocol = "YDL-FEEDBACK/1";

    // Publish the review as a unit. No partially drawn directory at the requested name.
    static void Review(Template scene,byte[] bytes,string output,int[] frames)
    {
        string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(output));
        AssetPathSafety.RejectReparsePoints(path);
        Require(!Path.Exists(path) && Directory.Exists(Path.GetDirectoryName(path)),"need new review directory under existing parent");
        string staging = path+"."+Guid.NewGuid().ToString("N")+".tmp";
        Require(!Path.Exists(staging),"review staging exists");
        try
        {
            Compare(scene,bytes,staging,string.Join(",",frames),new Stage(scene));
            Directory.Move(staging,path);
        }
        finally
        {
            if (Directory.Exists(staging))
            {
                AssetPathSafety.RejectReparsePoints(staging);
                foreach (var file in frames.SelectMany(f=>new[]{ $"a{f}.png",$"b{f}.png" })
                    .Concat(["world.json","compare.json","index.html"]))
                    File.Delete(Path.Combine(staging,file));
                Directory.Delete(staging);
            }
        }
    }

    public static int Run(string[] args)
    {
        var operation = args.FirstOrDefault() ?? "";
        string where = "arguments";
        string mode = operation switch
        {
            "preview" => "draft",
            "confirm" => "write-copy",
            _ => "read"
        };
        try
        {
            bool detail = args.LastOrDefault()=="--detail";
            if (detail && operation is "summary" or "query-range") args=args[..^1];
            bool scoped = args.LastOrDefault()=="--scoped" && operation is "summary" or "query-range";
            if (scoped) args=args[..^1];
            Require(args.Length>=2,"feedback operation project ...");
            where = "project";
            var (book,scene,scope,revision) = Open(args[1]);
            object data;
            switch (args)
            {
                case ["summary",_]:
                    data = FeedbackQuery.Summary(scene,scope,revision,detail,scoped);
                    break;
                case ["query-range",_,var range]:
                    where = "range";
                    data = FeedbackQuery.Read(scene,scope,revision,Load<ReviewRange>(range),detail,scoped);
                    break;
                case ["audit",_,_]:
                case ["preview",_,_,_]:
                case ["preview",_,_,_,"--frames",_]:
                case ["confirm",_,_,_,_,_]:
                    where = "policy";
                    var review = new Repair(scene,scope,revision,Load<RepairPolicy>(args[2]));
                    if (operation=="audit") { data=review.Audit(); break; }
                    where = "patch";
                    var outcome = review.Preview(book,Load<RepairPatch>(args[3]),s=>where=s);
                    if (operation=="confirm")
                    {
                        where = "token";
                        Require(args[4]==outcome.Token,"stale approval");
                        where = "destination";
                        Save(args[1],args[5],outcome.Book);
                    }
                    else if (args.Length==6)
                    {
                        where = "frames";
                        Require(Observation.ForPlayback(scene.Doc)==scene.Doc,"numeric only with substituted light");
                        Require((long)scene.Doc.OutputWidth*Raster.Height==(long)scene.Doc.OutputHeight*Raster.Width,
                            "numeric only for other aspect ratios");
                        Review(scene,outcome.Bytes,args[5],review.Frames);
                    }
                    data = outcome.Response(operation=="confirm",operation=="preview" && args.Length==6);
                    break;
                default:
                    where = "arguments";
                    throw new ArgumentException("summary book [--scoped] [--detail] | query-range book range [--scoped] [--detail] | audit book policy | preview book policy patch [--frames newDir] | confirm book policy patch token new.ydlp");
            }
            Print(new { protocol=Protocol,operation,mode,ok=true,data });
            return 0;
        }
        catch (Exception ex)
        {
            var j = ex as JsonException;
            int code = j!=null || where=="arguments" ? 2 : 1;
            object? evidence = ex switch { SolveFailure f=>f.Evidence, BindingFailure b=>b.Detail, _=>null };
            var error = new { where, message=ex.Message, path=j?.Path, line=j?.LineNumber, byteInLine=j?.BytePositionInLine,evidence };
            Console.OpenStandardError().Write(Encode(new { protocol=Protocol,operation,mode,ok=false,code,error }));
            return code;
        }
    }
}
