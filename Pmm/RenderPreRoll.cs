using Yukiori.Core;

namespace Yukiori.Application;

// The pinned offline runner seeks the project with (uint, CancellationToken)
// before advancing its clock. Settle the missing history only after that reset.
public sealed partial class SceneProjectSession
{
    internal sealed class RenderPreRoll(uint motionFrames, int heldTicks)
    {
        internal uint MotionFrames { get; } = motionFrames;
        internal int HeldTicks { get; } = heldTicks;
        internal int RemainingTicks { get; set; } = heldTicks;

        internal void VerifySettled()
        {
            if (RemainingTicks != 0)
                throw new InvalidOperationException("Incomplete offline physics pre-roll.");
        }
    }

    private RenderPreRoll? pendingPreRoll;

    internal RenderPreRoll PlanRenderPreRoll(int requested, int start)
    {
        const int ticksPerFrame = OfflineFramePlan.SimulationTicksPerSecond / OfflineFramePlan.SourceFramesPerSecond;
        int motionFrames = Math.Min(requested, start);
        var plan = new RenderPreRoll((uint)motionFrames, checked((requested - motionFrames) * ticksPerFrame));
        pendingPreRoll = plan.HeldTicks == 0 ? null : plan;
        return plan;
    }

    internal OriginalFrameScene Seek(uint frame, CancellationToken token)
    {
        var scene = Seek((double)frame, token);
        if (pendingPreRoll is not { } plan) return scene;
        pendingPreRoll = null;
        if (frame != 0) throw new InvalidOperationException("Expected physics pre-roll at frame zero.");

        const int maxInitializationSubsteps = 240; // SceneAnimationSession per-call limit.
        while (plan.RemainingTicks > 0)
        {
            int count = Math.Min(plan.RemainingTicks, maxInitializationSubsteps);
            scene = animation.StabilizePhysicsAtCurrentFrame(count, token);
            plan.RemainingTicks -= count;
        }
        return scene;
    }
}
