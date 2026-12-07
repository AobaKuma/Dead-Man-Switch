using Fortified;
using RimWorld;
using Verse;
using Verse.Sound;

namespace DMS
{
    /// <summary>
    /// 呼叫一波 RaidWave 援軍（伺服主機的保底警報用）。建築上的呼叫器改用 FFF 的 CompAlertEffector_RaidWave。
    /// Calls a RaidWave (used by the server hosts' fallback alarm). Caller buildings use FFF's CompAlertEffector_RaidWave.
    /// </summary>
    public static class BattleGroupCallUtility
    {
        /// <summary>成功呼叫回傳 true；受冷卻限制被擋下回傳 false。True when called; false when blocked by the cooldown.</summary>
        public static bool TryCall(RaidWaveDef raidWaveDef, Thing source, bool respectCooldown, SoundDef sound = null, EffecterDef effecter = null)
        {
            if (raidWaveDef == null || source?.MapHeld == null) return false;
            Map map = source.MapHeld;

            RaidWaveWorker worker = raidWaveDef.Worker;
            if (respectCooldown)
            {
                AcceptanceReport report = worker.CanResolve();
                if (!report.Accepted)
                {
                    Log.Message($"[DMS] {source.LabelCap} at {source.PositionHeld}: raid wave call blocked ({report.Reason}).");
                    return false;
                }
            }

            worker.Resolve(map);

            (sound ?? SoundDefOf.FlickSwitch).PlayOneShot(new TargetInfo(source.PositionHeld, map));
            effecter?.Spawn(source.PositionHeld, map).Cleanup();
            return true;
        }
    }
}
