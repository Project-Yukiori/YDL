using System.Text.Json;
using static Workspace;
using static Template;

// Only the launching person chooses paths, policy and authority. No tool accepts a file name.
sealed class McpBridge : IMcpBridge
{
    string IMcpBridge.ServerName => "ydl-feedback";
    IReadOnlyDictionary<string,object> IMcpBridge.Tools => Tools;
    record Summary(bool Detail=false);
    record Query(ReviewRange Range,bool Detail=false);
    record Audit();
    record Draft(RepairPatch Patch);
    record Approval(RepairPatch Patch,string Token);

    readonly ExternalPmx? selection;
    readonly string project;
    readonly string revision;
    readonly string? policy;
    readonly string? policyHash;
    readonly string? approved;
    readonly string? destination;
    bool saved;
    public Dictionary<string,object> Tools { get; } = new();

    void Add<T>(string name,string description,bool readOnly=true)
    {
        Tools.Add(name,new { name,description,inputSchema=Schema<T>(),
            annotations=new { readOnlyHint=readOnly,destructiveHint=false,openWorldHint=false } });
    }

    internal static string Local(string file)
    {
        string path=Path.GetFullPath(file);
        Require(!path.StartsWith(@"\\") && !path[Path.GetPathRoot(path)!.Length..].Contains(':') &&
            new DriveInfo(Path.GetPathRoot(path)!).DriveType!=DriveType.Network,"local files only");
        return path;
    }

    internal static string ApprovalToken(string value)
    {
        Require(value.Length==64 && value.All(char.IsAsciiHexDigit),"invalid approval");
        return value.ToUpperInvariant();
    }

    public McpBridge(string[] args, ExternalPmx? selection = null)
    {
        Require(args is [_] or [_,_] or [_,_,"--draft"] or [_,_,"--approve",_,_],"invalid launch");
        this.selection=selection;
        project=Local(args[0]);
        revision=Open(project, selection).Revision;
        Add<Summary>("summary","Read the selected actor, tracks, window, cuts and revision.");
        Add<Query>("query-range","Read a subrange of one selected track. Use the binding from summary.");
        if (args.Length==1) return;
        policy=Local(args[1]);
        policyHash=Hash(Encode(Load<RepairPolicy>(policy)));
        Add<Audit>("audit","Check the fixed policy and return protected frames, targets and audit digest.");
        if (args.Length==2) return;
        Add<Draft>("preview","Evaluate patch rounds in memory. No file is created.");
        if (args.Length==3) return;
        approved=ApprovalToken(args[3]);
        destination=Local(args[4]);
        SameFolder(project,destination,".ydlp");
        Add<Approval>("confirm","Recheck the exact externally authorized patch and token. Save once to the preselected new file.",false);
    }

    RepairPolicy Policy()
    {
        var value=Load<RepairPolicy>(policy!);
        Require(Hash(Encode(value))==policyHash,"stale policy");
        return value;
    }

    object Execute(string name,JsonElement args,Action<string> locate)
    {
        locate("project");
        var (book,scene,scope,current)=Open(project, selection);
        Require(current==revision,"stale project");
        locate("arguments");
        if (name=="summary")
            return FeedbackQuery.Summary(scene,scope,revision,Decode<Summary>(args).Detail,true);
        if (name=="query-range")
        {
            var query=Decode<Query>(args);
            locate("range");
            return FeedbackQuery.Read(scene,scope,revision,query.Range,query.Detail,true);
        }

        locate("policy");
        var repair=new Repair(scene,scope,revision,Policy());
        Require(repair.Frames.All(f=>f>=scope.Start && f<scope.End),"review pair exceeds selection");
        locate("arguments");
        if (name=="audit")
        {
            Decode<Audit>(args);
            return repair.Audit();
        }

        var confirm=name=="confirm" ? Decode<Approval>(args) : null;
        var patch=confirm==null ? Decode<Draft>(args).Patch : confirm.Patch;
        locate("patch");
        var outcome=repair.Preview(book,patch,locate);
        if (confirm!=null)
        {
            locate("approval");
            Require(!saved && approved==outcome.Token && ApprovalToken(confirm.Token)==approved,"stale approval");
            locate("project");
            Require(Open(project, selection).Revision==revision,"stale project");
            locate("policy");
            Policy();
            locate("destination");
            Save(project,destination!,outcome.Book);
            saved=true;
        }
        return outcome.Response(confirm!=null);
    }

    public object Call(string name,JsonElement args,bool structured)
    {
        string where="arguments";
        object Result(bool isError,object body)
        {
            var content=new[] { new { type="text",text=JsonSerializer.Serialize(body,McpServer.Wire) } };
            return structured ? new { isError,content,structuredContent=body } : new { isError,content };
        }
        try
        {
            var data=Execute(name,args,s=>where=s);
            return Result(false,data);
        }
        catch (Exception ex)
        {
            // Exact public reasons only (plus regex-validated safe FK rig diagnostics). Never forward raw dynamic messages or evidence.
            string message=ex.Message switch
            {
                "invalid approval" or "stale approval" or "stale policy" or "stale project" or "stale audit" or
                "destination exists" or "outside authorized track or window" or "query exceeds timeline" or
                "stale revision or actor binding" or "review pair exceeds selection" or
                "invalid repair channel or budgets" or "invalid targets or protected frames" or
                "cannot certify IK constraints" or "invalid append follower" or "requires independent FK rig" or
                "unsupported outside parents or physics" or "requires normalized single-axis FK keys" or
                "ambiguous rotation interval" or "impact outside repair window" or "manual lock" or
                "unapproved target" or "unapproved track or channel" or "protected beat or cut" or
                "angle budget" or "native angle budget" or "edit budget" or "round budget" or
                "empty round" or "duplicate edit" or "unchanged edit" or "invalid hinge angle" or
                "no local improvement" or "insufficient improvement" or "replay differs from draft" or
                "invalid contact guard" or "unverified baseline contact" or "contact regression" or
                "invalid support guard" or "unverified baseline support" or "support slide regression" or
                "missing protected geometry" or "protected point regression" or "unsafe framing or camera" => ex.Message,
                string s when (ex is InvalidDataException or SolveFailure) && McpDirector.TrySanitizeIndependentFkRigError(s) is string fkMsg => fkMsg,
                _ when ex is JsonException => "invalid arguments",
                _ => "request rejected"
            };
            return Result(true,new { where,message });
        }
    }
}
