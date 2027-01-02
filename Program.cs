using System.Text.Json;
using static Scene;

var outputMode = CliReport.Take(ref args, "Ydl");
try
{
    outputMode?.Select(args, "info", "preview", "apply", "undo");
    switch (args)
    {
        case ["preview",_,_]:
        case ["apply",_,_,_,_,_]:
            outputMode?.At("open", 1);
            var original = LoadShot(args[1]);
            var (result,report) = Prepare(original,args[2],outputMode);
            if (args[0]=="apply")
            {
                outputMode?.At("approval", args[3] != (string?)report["revision"] ? 3 : 4);
                Require(args[3]==(string?)report["revision"] && args[4]==(string?)report["nextRevision"],"stale preview");
                outputMode?.At("save", 5);
                result.Save(args[5]);
            }
            if (outputMode == null) Console.WriteLine(report.ToJsonString());
            else outputMode.Success(new { revision = (string?)report["revision"],
                nextRevision = (string?)report["nextRevision"], editCount = report["edits"]!.AsArray().Count });
            break;
        case ["undo",var current,var previous,var script,var revision,var output]:
            outputMode?.At("open", 2);
            var old = LoadShot(previous);
            outputMode?.At("approval", 4);
            Require(Revision(old)==revision, "undo history mismatch");
            var expected = Revision(Prepare(old,script,outputMode,3).Result);
            outputMode?.At("open", 1);
            var actual = Revision(LoadShot(current));
            outputMode?.At("history");
            Require(expected==actual, "undo history mismatch");
            outputMode?.At("save", 5);
            old.Save(output);
            outputMode?.Success(new { revision = Revision(old) });
            break;
        case ["info",var input]:
            outputMode?.At("open", 1);
            var package = LoadShot(input);
            if (outputMode != null)
            {
                outputMode.Success(new { format = "YDLP1", revision = Revision(package), capacity = package.Capacity() });
                break;
            }
            Console.WriteLine(JsonSerializer.Serialize(new {
                format = "YDLP1", mode = "embedded", revision = Revision(package),
                usage = "Ydl show or preview. Move this package alone. Keep scripts and prior versions for undo.",
                resources = package.Manifest.Resources, capacity = package.Capacity()
            }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
            break;
        case ["show",var path]:
            Console.OpenStandardOutput().Write(LoadShot(path).Source);
            break;
        default: throw new ArgumentException("preview input script | apply input script revision nextRevision output | undo current previous script revision output | info input | show input");
    }
    return 0;
}
catch (Exception e)
{
    if (outputMode != null) return outputMode.Fail(e);
    Console.Error.WriteLine(JsonSerializer.Serialize(new {error=e.Message}));
    return 1;
}
