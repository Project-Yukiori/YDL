using System.Text.Json;
using static Scene;

try
{
    switch (args)
    {
        case ["preview",_,_]:
        case ["apply",_,_,_,_,_]:
            var (result,report) = Prepare(LoadShot(args[1]),args[2]);
            if (args[0]=="apply")
            {
                Require(args[3]==(string?)report["revision"] && args[4]==(string?)report["nextRevision"],"stale preview");
                result.Save(args[5]);
            }
            Console.WriteLine(report.ToJsonString());
            break;
        case ["undo",var current,var previous,var script,var revision,var output]:
            var old = LoadShot(previous);
            Require(Revision(old)==revision && Revision(Prepare(old,script).Result)==Revision(LoadShot(current)),
                "undo history mismatch");
            old.Save(output);
            break;
        case ["show",var path]:
            Console.OpenStandardOutput().Write(LoadShot(path).Source);
            break;
        default: throw new ArgumentException("preview input script | apply input script revision nextRevision output | undo current previous script revision output | show input");
    }
    return 0;
}
catch (Exception e)
{
    Console.Error.WriteLine(JsonSerializer.Serialize(new {error=e.Message}));
    return 1;
}
