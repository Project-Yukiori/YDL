using System.Numerics;
using System.Text.Json;
using J = System.Text.Json.JsonElement;

static partial class Scene
{
    // Intrinsic rotation. Post-multiply the original local orientation, leaving translation untouched.
    static void Rotate(J pose,string axis,string text,Dictionary<J,byte[]> fields)
    {
        Vector3 unit = axis switch {
            "x"=>Vector3.UnitX, "y"=>Vector3.UnitY, "z"=>Vector3.UnitZ,
            _=>throw new InvalidDataException("rotation axis must be x, y or z")
        };
        double degrees = JsonSerializer.Deserialize<double>(text);
        Require(double.IsFinite(degrees) && degrees is >=-180 and <=180 && degrees!=0,
            "expected nonzero rotation in [-180,180] degrees");
        var q = new Quaternion(Single(pose[3],"qx"),Single(pose[4],"qy"),Single(pose[5],"qz"),Single(pose[6],"qw"));
        Require(float.IsFinite(q.LengthSquared()) && q.LengthSquared()>0,"invalid input orientation");
        double halfAngle = degrees * Math.PI / 360;
        var delta = new Quaternion(unit*(float)Math.Sin(halfAngle),(float)Math.Cos(halfAngle));
        var result = Quaternion.Normalize(Quaternion.Normalize(q)*delta);
        float[] values = [result.X,result.Y,result.Z,result.W];
        Require(values.All(float.IsFinite),"invalid rotated orientation");
        for (int i=0;i<4;i++)
            Require(fields.TryAdd(pose[i+3],JsonSerializer.SerializeToUtf8Bytes(values[i])),"duplicate rotation");
    }
}
