using System.Collections.Generic;
using RimWorld;
using RimWorld.Planet;
using RimWorld.QuestGen;
using UnityEngine;
using Verse;

namespace DMS
{
    /// <summary>
    /// 仿 QuestPart_SubquestGenerator_RelicHunt 的鏈式產生器:
    /// 每階段在執行期用固定的 slate 生成一個交付子任務,
    /// 監聽子任務回報的成功/失敗訊號來推進或結算。
    /// </summary>
    public class QuestPart_SupplyChainGenerator : QuestPartActivable
    {
        public ThingCategoryDef category;
        public QuestScriptDef subquestDef;
        public MapParent mapParent;
        // 收貨的艦隊據點(見 FleetSettlementBridge);null 時交付物照舊銷毀。Receiving fleet town; null keeps the old destroy.
        public Settlement destination;
        public Faction destinationFaction;
        public string issuerUnit;
        public string issuerFactionName;
        public int challengeRating = 1;

        public int totalStages;
        public List<int> stageCounts;  // 每期要求數量(超重階段已拆期)
        public List<int> stageTiers;   // 每期所屬階段(0-based),決定報酬加成與期限
        // 以下三項只供拆期功能之前建立的舊合約讀檔使用(stageCounts 為 null)
        public int baseCount;
        public float countGrowth;
        public int maxCountPerStage = int.MaxValue;
        public float unitValue;      // 類別中位單價(由 node 於生成時計算)
        public float rewardMarkup;   // 報酬 = 實際交付市值 × markup
        public float rewardGrowth;   // 每階段額外報酬加成
        public float rewardValueCapFactor = 1.5f; // 實際交付市值計價上限 = 合約估值 × factor
        public float stageDeadlineDays;
        public float deadlineDaysPerStage;
        public IntRange stageIntervalTicksRange;  // 階段之間的隨機間隔

        public string signalChainCompleted;
        public string signalChainSettled;
        public string signalChainAllFailed;

        // runtime state
        public int currentStage;        // 0-based
        public int stagesCompleted;
        private string activeStageSuccessSignal;
        private string activeStageFailSignal;
        private Quest activeSubquest;
        private bool started;
        private int nextStageTick = -1;   // 下一階段的排程 tick(-1 = 無排程)

        /// <summary>第 stage 階段(0-based)的要求數量:基數 × 成長率^stage,夾在 maxCount 內。</summary>
        public static int StageCount(int baseCount, float growth, int stage, int maxCount)
        {
            int n = Mathf.RoundToInt(baseCount * Mathf.Pow(growth, stage));
            return Mathf.Clamp(n, 1, Mathf.Max(1, maxCount));
        }

        public override string DescriptionPart =>
            "DMS_SupplyChain_Progress".Translate(stagesCompleted, totalStages);

        public override void Notify_QuestSignalReceived(Signal signal)
        {
            base.Notify_QuestSignalReceived(signal);
            if (State != QuestPartState.Enabled) return;

            // 啟用(母任務被接受)後生成第一階段
            if (!started && signal.tag == inSignalEnable)
            {
                started = true;
                GenerateStage();
                return;
            }
            if (activeStageSuccessSignal != null && signal.tag == activeStageSuccessSignal)
            {
                stagesCompleted++;
                currentStage++;
                activeSubquest = null;
                if (currentStage >= totalStages)
                {
                    Complete();
                    Find.SignalManager.SendSignal(new Signal(signalChainCompleted));
                }
                else
                {
                    ScheduleNextStage();
                }
                return;
            }
            if (activeStageFailSignal != null && signal.tag == activeStageFailSignal)
            {
                activeSubquest = null;
                nextStageTick = -1;
                Complete();
                Find.SignalManager.SendSignal(new Signal(
                    stagesCompleted > 0 ? signalChainSettled : signalChainAllFailed));
            }
        }

        /// <summary>以隨機間隔排程下一階段;間隔為 0 時立即生成。</summary>
        private void ScheduleNextStage()
        {
            int interval = stageIntervalTicksRange.RandomInRange;
            if (interval <= 0)
            {
                GenerateStage();
                return;
            }
            nextStageTick = Find.TickManager.TicksGame + interval;
            Messages.Message(
                SupplyChainText.Resolve("intervalMessage",
                    "issuerUnit", issuerUnit,
                    "days", ((float)interval / GenDate.TicksPerDay).ToString("0.#")),
                MessageTypeDefOf.NeutralEvent, false);
        }

        public override void QuestPartTick()
        {
            base.QuestPartTick();
            if (nextStageTick >= 0 && Find.TickManager.TicksGame >= nextStageTick)
            {
                nextStageTick = -1;
                GenerateStage();
            }
        }

        private void GenerateStage()
        {
            Map map = mapParent?.Map ?? Find.AnyPlayerHomeMap;
            if (map == null)
            {
                // 沒有可用地圖:直接結算
                Complete();
                Find.SignalManager.SendSignal(new Signal(
                    stagesCompleted > 0 ? signalChainSettled : signalChainAllFailed));
                return;
            }

            int count;
            int tier;
            if (stageCounts != null)
            {
                count = stageCounts[currentStage];
                tier = stageTiers[currentStage];
            }
            else
            {
                // 舊合約:期數不變,但存檔裡的上限可能裝不下,改用重新估算的上限
                int podLimit = (quest.root?.root as QuestNode_Root_SupplyChain)?.MaxCountPerStage(category) ?? int.MaxValue;
                count = StageCount(baseCount, countGrowth, currentStage, Mathf.Min(maxCountPerStage, podLimit));
                tier = currentStage;
            }
            // 報酬按實際交付市值 × rewardFactor 計價(上限 = 合約估值 × cap);
            // rewardValue 為合約估值,供訊號未帶實際市值時退回使用
            float rewardFactor = rewardMarkup * Mathf.Pow(rewardGrowth, tier);
            float contractValue = count * unitValue;
            float deadline = stageDeadlineDays + deadlineDaysPerStage * tier;

            activeStageSuccessSignal = $"Quest{quest.id}.Stage{currentStage}Success";
            activeStageFailSignal = $"Quest{quest.id}.Stage{currentStage}Fail";

            Slate slate = new Slate();
            slate.Set("map", map);
            slate.Set("category", category);
            slate.Set("categoryLabel", category.label);
            slate.Set("targetCount", count);
            slate.Set("stage", currentStage + 1);
            slate.Set("totalStages", totalStages);
            slate.Set("rewardValue", contractValue * rewardFactor);
            slate.Set("rewardFactor", rewardFactor);
            slate.Set("rewardValueCap", contractValue * rewardValueCapFactor);
            slate.Set("deadlineDays", deadline);
            slate.Set("stageSuccessSignal", activeStageSuccessSignal);
            slate.Set("stageFailSignal", activeStageFailSignal);
            slate.Set("issuerUnit", issuerUnit);
            slate.Set("issuerFactionName", issuerFactionName);
            slate.Set("challengeRating", challengeRating);
            // 據點在階段之間被毀或易主就不再送過去。Stop routing to a town destroyed or lost between stages.
            if (destination != null && !destination.Destroyed && destination.Faction == destinationFaction)
                slate.Set("destination", destination);

            activeSubquest = QuestUtility.GenerateQuestAndMakeAvailable(subquestDef, slate);
            if (activeSubquest == null)
            {
                // QuestGen 內部出錯會回 null(已記 error);視同本階段失敗結算
                Log.Error($"[DMS] Failed to generate supply delivery subquest for quest {quest.id}, stage {currentStage + 1}.");
                Complete();
                Find.SignalManager.SendSignal(new Signal(
                    stagesCompleted > 0 ? signalChainSettled : signalChainAllFailed));
                return;
            }
            activeSubquest.parent = quest;

            // autoAccept 子任務:階段開始信件由 QuestPart_SpawnSupplyPod 在補給艙空投時發出
            // (帶著陸點作為 look target);未自動接受時才退回原版「新任務」信件
            if (activeSubquest.State != QuestState.Ongoing)
                QuestUtility.SendLetterQuestAvailable(activeSubquest);
        }

        public override void ExposeData()
        {
            base.ExposeData();
            Scribe_Defs.Look(ref category, "category");
            Scribe_Defs.Look(ref subquestDef, "subquestDef");
            Scribe_Values.Look(ref issuerUnit, "issuerUnit");
            Scribe_Values.Look(ref issuerFactionName, "issuerFactionName");
            Scribe_Values.Look(ref challengeRating, "challengeRating", 1);
            Scribe_References.Look(ref mapParent, "mapParent");
            Scribe_References.Look(ref destination, "destination");
            Scribe_References.Look(ref destinationFaction, "destinationFaction");
            Scribe_Values.Look(ref totalStages, "totalStages");
            Scribe_Collections.Look(ref stageCounts, "stageCounts", LookMode.Value);
            Scribe_Collections.Look(ref stageTiers, "stageTiers", LookMode.Value);
            Scribe_Values.Look(ref baseCount, "baseCount");
            Scribe_Values.Look(ref countGrowth, "countGrowth");
            Scribe_Values.Look(ref maxCountPerStage, "maxCountPerStage", int.MaxValue);
            Scribe_Values.Look(ref unitValue, "unitValue");
            Scribe_Values.Look(ref rewardMarkup, "rewardMarkup");
            Scribe_Values.Look(ref rewardGrowth, "rewardGrowth");
            Scribe_Values.Look(ref rewardValueCapFactor, "rewardValueCapFactor", 1.5f);
            Scribe_Values.Look(ref stageDeadlineDays, "stageDeadlineDays");
            Scribe_Values.Look(ref deadlineDaysPerStage, "deadlineDaysPerStage");
            Scribe_Values.Look(ref stageIntervalTicksRange, "stageIntervalTicksRange");
            Scribe_Values.Look(ref nextStageTick, "nextStageTick", -1);
            Scribe_Values.Look(ref signalChainCompleted, "signalChainCompleted");
            Scribe_Values.Look(ref signalChainSettled, "signalChainSettled");
            Scribe_Values.Look(ref signalChainAllFailed, "signalChainAllFailed");
            Scribe_Values.Look(ref currentStage, "currentStage");
            Scribe_Values.Look(ref stagesCompleted, "stagesCompleted");
            Scribe_Values.Look(ref activeStageSuccessSignal, "activeStageSuccessSignal");
            Scribe_Values.Look(ref activeStageFailSignal, "activeStageFailSignal");
            Scribe_References.Look(ref activeSubquest, "activeSubquest");
            Scribe_Values.Look(ref started, "started");
        }
    }
}
