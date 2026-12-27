using System.Collections.Generic;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using RimWorld.QuestGen;
using Verse;

namespace DMS
{
    /// <summary>categoryPool 的 XML 條目:類別 + 數量係數(高價值類別用較低係數)。</summary>
    public class SupplyCategoryOption
    {
        public ThingCategoryDef category;
        public float countFactor = 1f;
    }

    /// <summary>
    /// 母任務 root:選定一個 ThingCategory,掛上子任務鏈產生器。
    /// 玩家接受母任務後,產生器立刻生成第一階段交付子任務。
    /// </summary>
    public class QuestNode_Root_SupplyChain : QuestNode
    {
        public List<SupplyCategoryOption> categoryPool;
        public QuestScriptDef subquestDef;
        public RulePackDef issuerNamePack;   // 發包單位名稱生成規則
        public PawnKindDef askerKind;        // 後勤調度員的 PawnKind(null 則由陣營隨機)

        // 難度點數 → 挑戰等級(任務面板骷髏數,1~3)
        public SimpleCurve pointsToChallengeRatingCurve;
        // 難度點數 → 期望階段數,加上隨機擾動後夾在 stagesClamp 內
        public SimpleCurve pointsToStagesCurve;
        public IntRange stagesJitter = new IntRange(-1, 1);
        public IntRange stagesClamp = new IntRange(2, 5);
        public float countGrowthPerStage = 1.6f;      // 每階段數量成長倍率
        // 難度點數 → 第一階段要求的總市值
        public SimpleCurve pointsToRequestValueCurve;
        public float rewardMarkup = 1.35f;            // 報酬 = 實際交付市值 × markup
        public float rewardGrowthPerStage = 1.1f;     // 每階段額外報酬加成(數量成長之外的溢價)
        // 實際交付市值的計價上限 = 合約估值 × factor,避免用高價品灌報酬
        public float rewardValueCapFactor = 1.5f;
        // 每期要求數量的載重上限 = 補給艙載重 × fraction ÷ 類別偏重單重(HeavyUnitMass)
        public float massCapacityUseFraction = 0.9f;
        // 超重的階段會拆成多期交付;拆期後的總期數上限
        public int maxStagesAfterSplit = 8;
        // 完成獎勵:全部階段完成時,按合約貨物總市值 × factor 給予原版式獎勵選項
        public float completionBonusFactor = 0.4f;
        public FactionDef giverFactionDef;            // 好感度獎勵選項的發包陣營(可空)
        public float stageDeadlineDays = 5f;          // 每階段期限(天)
        public float deadlineDaysPerStage = 1f;       // 每階段追加期限(天)
        public FloatRange stageIntervalDaysRange = new FloatRange(1f, 3f); // 階段間隨機間隔(天)

        protected override bool TestRunInt(Slate slate)
        {
            if (categoryPool.NullOrEmpty()
                || subquestDef == null
                || QuestGen_Get.GetMap(false, null) == null
                || !categoryPool.Any(o => MedianUnitValue(o.category) > 0f))
                return false;
            // 調度員可自動生成(canGeneratePawn),只需陣營存在、未被殲滅且非敵對
            Faction f = giverFactionDef != null
                ? Find.FactionManager.FirstFactionOfDef(giverFactionDef)
                : null;
            return f != null && !f.defeated && !f.HostileTo(Faction.OfPlayer);
        }

        /// <summary>類別內可交易物品的中位市值(對奢侈品離群值穩健)。無有效物品時回傳 0。</summary>
        public static float MedianUnitValue(ThingCategoryDef cat) => StatPercentile(cat, StatDefOf.MarketValue, 0.5f);

        /// <summary>
        /// 類別內可交易物品的偏重單重(kg,第 90 百分位)。無有效物品時回傳 0。
        /// 用中位數會低估:花崗岩磚 1.25kg、石磚中位 1.1kg,照中位數要求的數量整艙都裝不下。
        /// 不取最大值則是避免單一極重物品把上限壓得過低。
        /// </summary>
        public static float HeavyUnitMass(ThingCategoryDef cat) => StatPercentile(cat, StatDefOf.Mass, 0.9f);

        private static float StatPercentile(ThingCategoryDef cat, StatDef stat, float percentile)
        {
            if (cat == null) return 0f;
            List<float> vals = new List<float>();
            foreach (ThingDef d in cat.DescendantThingDefs)
            {
                if (d.category != ThingCategory.Item || !d.PlayerAcquirable) continue;
                float v = d.GetStatValueAbstract(stat);
                if (v > 0f) vals.Add(v);
            }
            if (vals.Count == 0) return 0f;
            vals.Sort();
            return vals[UnityEngine.Mathf.CeilToInt((vals.Count - 1) * percentile)];
        }

        /// <summary>
        /// 收貨據點對這個類別的需求:取類別內按市值均勻分布的至多 5 種物品,平均它們的需求係數。
        /// 沒有收貨據點時一律為 1(等機率)。
        /// The receiving town's demand for a category: the mean demand of up to 5 items spread evenly by market value.
        /// Always 1 (equal odds) without a receiving town.
        /// </summary>
        private static float CategoryDemand(Settlement destination, ThingCategoryDef cat)
        {
            if (destination == null || cat == null) return 1f;
            List<ThingDef> defs = cat.DescendantThingDefs
                .Where(d => d.category == ThingCategory.Item && d.PlayerAcquirable && d.BaseMarketValue > 0f)
                .OrderBy(d => d.BaseMarketValue)
                .ToList();
            if (defs.Count == 0) return 1f;
            const int samples = 5;
            int n = System.Math.Min(samples, defs.Count);
            float total = 0f;
            for (int i = 0; i < n; i++)
            {
                total += FleetSettlementBridge.Demand(destination, defs[i * defs.Count / n]);
            }
            return total / n;
        }

        /// <summary>子任務補給艙的載重上限(kg);讀不到時回傳 0(不設限)。</summary>
        private float PodMassCapacity()
        {
            ThingDef pod = (subquestDef?.root as QuestNode_Root_SupplyDelivery)?.podDef;
            return pod?.GetCompProperties<CompProperties_Transporter>()?.massCapacity ?? 0f;
        }

        /// <summary>單期數量上限:以偏重單重估算仍裝得進補給艙的數量;算不出來時不設限。</summary>
        public int MaxCountPerStage(ThingCategoryDef cat)
        {
            float unitMass = HeavyUnitMass(cat);
            float massCap = PodMassCapacity();
            if (unitMass <= 0f || massCap <= 0f) return int.MaxValue;
            return UnityEngine.Mathf.Max(1,
                UnityEngine.Mathf.FloorToInt(massCap * massCapacityUseFraction / unitMass));
        }

        /// <summary>
        /// 排定每一期的數量與所屬階段:階段數量照成長率增加,超過單期上限的階段平均拆成多期。
        /// 同一階段拆出的各期共用該階段的報酬加成與期限。總期數達到 maxStages 就截止。
        /// </summary>
        public static void PlanStages(int baseCount, float growth, int plannedStages, int maxCount, int maxStages,
            List<int> counts, List<int> tiers)
        {
            for (int tier = 0; tier < plannedStages; tier++)
            {
                int remaining = QuestPart_SupplyChainGenerator.StageCount(baseCount, growth, tier, int.MaxValue);
                int parts = (remaining - 1) / maxCount + 1;
                for (; parts > 0; parts--)
                {
                    if (counts.Count >= maxStages) return;
                    int count = (remaining - 1) / parts + 1;
                    counts.Add(count);
                    tiers.Add(tier);
                    remaining -= count;
                }
            }
        }

        protected override void RunInt()
        {
            Slate slate = QuestGen.slate;
            Quest quest = QuestGen.quest;
            Map map = QuestGen_Get.GetMap(false, null);
            slate.Set("map", map);

            Faction giverFaction = giverFactionDef != null
                ? Find.FactionManager.FirstFactionOfDef(giverFactionDef)
                : null;
            // 有外部橋接時,貨物送往離殖民地最近的艦隊據點(見 FleetSettlementBridge);沒有就照舊交付後銷毀。
            // With an external bridge the cargo goes to the fleet town nearest the colony; otherwise it is destroyed as before.
            Settlement destination = FleetSettlementBridge.SupplyDestination(giverFaction, map.Tile);

            // 只從能算出單價的類別中挑選;有收貨據點時,據點越缺的類別越容易被要求
            // Only categories with a unit value; with a receiving town, what it lacks most is asked for most often
            SupplyCategoryOption pick = categoryPool
                .Where(o => MedianUnitValue(o.category) > 0f)
                .RandomElementByWeight(o => CategoryDemand(destination, o.category));

            // 要求數量 = 難度點數映射的要求總市值 ÷ 類別中位單價
            float points = slate.Get<float>("points", 300f);

            // 挑戰等級:點數映射,夾在 1~3
            int challengeRating = UnityEngine.Mathf.Clamp(
                UnityEngine.Mathf.RoundToInt(pointsToChallengeRatingCurve?.Evaluate(points) ?? 1f), 1, 3);
            quest.challengeRating = challengeRating;

            // 階段數:點數曲線 + 隨機擾動(超重拆期前)
            int plannedStages = UnityEngine.Mathf.Clamp(
                UnityEngine.Mathf.RoundToInt(pointsToStagesCurve?.Evaluate(points) ?? 3f)
                    + stagesJitter.RandomInRange,
                stagesClamp.min, stagesClamp.max);
            float requestValue = pointsToRequestValueCurve != null
                ? pointsToRequestValueCurve.Evaluate(points)
                : points * 2f;
            float unitValue = MedianUnitValue(pick.category);

            int baseCount = UnityEngine.Mathf.Max(1,
                UnityEngine.Mathf.RoundToInt(requestValue / unitValue * pick.countFactor));

            // 超過補給艙載重的階段拆成多期
            List<int> stageCounts = new List<int>();
            List<int> stageTiers = new List<int>();
            PlanStages(baseCount, countGrowthPerStage, plannedStages, MaxCountPerStage(pick.category),
                UnityEngine.Mathf.Max(plannedStages, maxStagesAfterSplit), stageCounts, stageTiers);
            int totalStages = stageCounts.Count;

            slate.Set("category", pick.category);
            slate.Set("categoryLabel", pick.category.label);
            slate.Set("totalStages", totalStages);
            slate.Set("firstCount", stageCounts[0]);
            slate.Set("deadlineDays", stageDeadlineDays);

            // 全部階段的大約需求總量(取概數供文本使用)與合約貨物總市值
            int approxTotalCount = stageCounts.Sum();
            float totalCargoValue = approxTotalCount * unitValue;
            if (approxTotalCount >= 100)
                approxTotalCount = approxTotalCount / 10 * 10;
            else if (approxTotalCount >= 20)
                approxTotalCount = approxTotalCount / 5 * 5;
            slate.Set("approxTotalCount", approxTotalCount);

            // 後勤調度員:只從自由的 WorldPawn 中挑(排除地圖上的訪客/囚犯),
            // 沒有合適人選時以 askerKind 自動生成一名並送入世界池(canGeneratePawn)。
            // slate "asker" 讓描述規則可用 [asker_nameFull]/[asker_pronoun]/[asker_possessive]
            Pawn asker = null;
            if (giverFaction != null)
            {
                asker = QuestGen_Pawns.GetPawn(quest, new QuestGen_Pawns.GetPawnParms
                {
                    mustBeOfKind = askerKind,
                    mustBeOfFaction = giverFaction,
                    mustBeWorldPawn = true,
                    canGeneratePawn = true,
                    ifWorldPawnThenMustBeFree = true,
                    mustBeNonHostileToPlayer = true,
                });
            }
            slate.Set("asker", asker);
            string issuerFactionName = giverFaction?.Name ?? "DMS_SupplyChain_FallbackIssuer".Translate().ToString();
            slate.Set("issuerFactionName", issuerFactionName);

            // 發包單位名稱在生成時決定一次,貫穿描述與所有階段信件
            string issuerUnit = issuerNamePack != null
                ? NameGenerator.GenerateName(issuerNamePack)
                : "the Colonial Fleet quartermaster corps";
            slate.Set("issuerUnit", issuerUnit);

            string chainCompleted = QuestGenUtility.HardcodedSignalWithQuestID("chain.Completed");
            string chainSettled = QuestGenUtility.HardcodedSignalWithQuestID("chain.Settled");
            string chainAllFailed = QuestGenUtility.HardcodedSignalWithQuestID("chain.AllFailed");

            QuestPart_SupplyChainGenerator generator = new QuestPart_SupplyChainGenerator
            {
                inSignalEnable = slate.Get<string>("inSignal"),
                issuerUnit = issuerUnit,
                issuerFactionName = issuerFactionName,
                challengeRating = challengeRating,
                category = pick.category,
                subquestDef = subquestDef,
                totalStages = totalStages,
                stageCounts = stageCounts,
                stageTiers = stageTiers,
                unitValue = unitValue,
                rewardMarkup = rewardMarkup,
                rewardGrowth = rewardGrowthPerStage,
                rewardValueCapFactor = rewardValueCapFactor,
                stageDeadlineDays = stageDeadlineDays,
                deadlineDaysPerStage = deadlineDaysPerStage,
                stageIntervalTicksRange = new IntRange(
                    (int)(stageIntervalDaysRange.min * GenDate.TicksPerDay),
                    (int)(stageIntervalDaysRange.max * GenDate.TicksPerDay)),
                mapParent = map.Parent,
                destination = destination,
                destinationFaction = destination?.Faction,
                signalChainCompleted = chainCompleted,
                signalChainSettled = chainSettled,
                signalChainAllFailed = chainAllFailed,
            };
            quest.AddPart(generator);

            // ===== 完成獎勵選項 (原版 QuestPart_Choice) =====
            // 必須排在 QuestPart_QuestEnd 之前:QuestPart 預設只在任務 Ongoing 時收訊號,
            // 若 QuestEnd 先處理 chainCompleted,後面的獎勵 part 會被跳過而永遠不發放。
            float bonusValue = totalCargoValue * completionBonusFactor;

            // 原版 GiveRewards 在 giverFaction != null 時會直接評估 asker.royalty,
            // asker 為 null 會 NRE。無調度員可當 asker 時退回純物資獎勵。
            Faction rewardFaction = asker != null ? giverFaction : null;

            RewardsGeneratorParams rewardParms = new RewardsGeneratorParams
            {
                rewardValue = bonusValue,
                thingRewardItemsOnly = true,
                allowGoodwill = rewardFaction != null,
                giverFaction = rewardFaction,
            };
            // 只在 chainCompleted (全部階段完成) 時發放;中途結算不觸發
            QuestGen_Rewards.GiveRewards(quest, rewardParms, chainCompleted,
                "DMS_SupplyChain_BonusLetterLabel".Translate(),
                "DMS_SupplyChain_BonusLetterText".Translate(),
                asker: asker);

            // 三種結局:全部完成=成功 / 中途截止但有完成階段=結案(未知結果) / 一階段都沒完成=失敗
            quest.AddPart(new QuestPart_QuestEnd
            {
                inSignal = chainCompleted,
                outcome = QuestEndOutcome.Success,
                sendLetter = true,
                playSound = true,
            });
            quest.AddPart(new QuestPart_QuestEnd
            {
                inSignal = chainSettled,
                outcome = QuestEndOutcome.Unknown,
                sendLetter = true,
                playSound = true,
            });
            quest.AddPart(new QuestPart_QuestEnd
            {
                inSignal = chainAllFailed,
                outcome = QuestEndOutcome.Fail,
                sendLetter = true,
                playSound = true,
            });
        }
    }
}
