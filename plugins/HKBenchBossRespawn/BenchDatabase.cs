using System;
using System.Collections.Generic;
using GlobalEnums;

namespace HKBenchBossRespawn
{
    public sealed class BenchInfo
    {
        public string Id { get; }
        public string SceneName { get; }
        public string DefaultMarker { get; }
        public MapZone Zone { get; }
        public string AreaCn { get; }
        public string NameCn { get; }
        public string AreaEn { get; }
        public string NameEn { get; }

        public BenchInfo(
            string id,
            string sceneName,
            string defaultMarker,
            MapZone zone,
            string areaCn,
            string nameCn,
            string areaEn,
            string nameEn)
        {
            Id = id;
            SceneName = sceneName;
            DefaultMarker = defaultMarker;
            Zone = zone;
            AreaCn = areaCn;
            NameCn = nameCn;
            AreaEn = areaEn;
            NameEn = nameEn;
        }
    }

    public static class BenchDatabase
    {
        public static readonly List<BenchInfo> AllBenches = new List<BenchInfo>
        {
            new BenchInfo("Bench_Town", "Town", "RestBench", MapZone.TOWN, "德特茅斯", "广场长椅", "Dirtmouth", "Town Bench"),

            new BenchInfo("Bench_Crossroads_Stag", "Crossroads_47", "RestBench", MapZone.CROSSROADS, "遗忘十字路", "鹿角虫站长椅", "Crossroads", "Stag Station"),
            new BenchInfo("Bench_Crossroads_Salubra", "Crossroads_04", "RestBench", MapZone.CROSSROADS, "遗忘十字路", "萨鲁巴护符店外长椅", "Crossroads", "Salubra"),
            new BenchInfo("Bench_Crossroads_Spa", "Crossroads_30", "RestBench", MapZone.CROSSROADS, "遗忘十字路", "温泉长椅", "Crossroads", "Hot Spring"),
            new BenchInfo("Bench_Black_Egg", "Room_Final_Boss_Atrium", "RestBench", MapZone.FINAL_BOSS, "黑卵圣殿", "圣殿内长椅", "Black Egg Temple", "Black Egg Temple"),
            new BenchInfo("Bench_Ancestral_Mound", "Crossroads_ShamanTemple", "BoneBench", MapZone.SHAMAN_TEMPLE, "遗忘十字路", "先祖山丘长椅", "Crossroads", "Ancestral Mound"),

            new BenchInfo("Bench_Greenpath_Entrance", "Fungus1_01b", "RestBench", MapZone.GREEN_PATH, "苍绿之径", "入口瀑布长椅", "Greenpath", "Entrance Waterfall"),
            new BenchInfo("Bench_Greenpath_Lake", "Room_Slug_Shrine", "RestBench", MapZone.GREEN_PATH, "苍绿之径", "乌恩之湖神龛长椅", "Greenpath", "Lake of Unn"),
            new BenchInfo("Bench_Greenpath_Stone", "Fungus1_37", "RestBench", MapZone.GREEN_PATH, "苍绿之径", "石之庇护所长椅", "Greenpath", "Stone Sanctuary"),
            new BenchInfo("Bench_Greenpath_Stag", "Fungus1_16_alt", "RestBench", MapZone.GREEN_PATH, "苍绿之径", "鹿角虫站长椅", "Greenpath", "Stag Station"),
            new BenchInfo("Bench_Greenpath_Toll", "Fungus1_31", "RestBench", MapZone.GREEN_PATH, "苍绿之径", "下部收费长椅", "Greenpath", "Lower Toll"),
            new BenchInfo("Bench_Nailmaster_Sheo", "Fungus1_15", "RestBench", MapZone.GREEN_PATH, "苍绿之径", "骨钉大师席奥小屋", "Greenpath", "Nailmaster Sheo"),

            new BenchInfo("Bench_Nailmaster_Mato", "Room_nailmaster", "RestBench", MapZone.CLIFFS, "呼啸悬崖", "骨钉大师马托小屋", "Howling Cliffs", "Nailmaster Mato"),

            new BenchInfo("Bench_Queens_Station", "Fungus2_02", "RestBench", MapZone.QUEENS_STATION, "真菌荒地", "王后驿站长椅", "Fungal Wastes", "Queen's Station"),
            new BenchInfo("Bench_Leg_Eater", "Fungus2_26", "RestBench", MapZone.WASTES, "真菌荒地", "食腿者长椅", "Fungal Wastes", "Leg Eater"),
            new BenchInfo("Bench_Mantis_Village", "Fungus2_31", "RestBench", MapZone.MANTIS_VILLAGE, "真菌荒地", "螳螂村长椅", "Fungal Wastes", "Mantis Village"),
            new BenchInfo("Bench_Bretta_Fungal", "Fungus2_13", "RestBench", MapZone.WASTES, "真菌荒地", "下部布蕾塔旁长椅", "Fungal Wastes", "Fungal Lower"),

            new BenchInfo("Bench_Archives", "Fungus3_archive", "RestBench", MapZone.FOG_CANYON, "雾之峡谷", "教师档案馆长椅", "Fog Canyon", "Teacher's Archives"),

            new BenchInfo("Bench_City_Quirrel", "Ruins1_02", "RestBench", MapZone.CITY, "泪水之城", "奎若观景长椅", "City of Tears", "Quirrel Bench"),
            new BenchInfo("Bench_City_Toll", "Ruins1_31", "RestBench", MapZone.CITY, "泪水之城", "中部收费长椅", "City of Tears", "City Toll"),
            new BenchInfo("Bench_City_Storerooms", "Ruins1_29", "RestBench", MapZone.CITY, "泪水之城", "城市仓库长椅", "City of Tears", "City Storerooms"),
            new BenchInfo("Bench_Watchers_Spire", "Ruins1_18", "RestBench", MapZone.LURIENS_TOWER, "泪水之城", "守望者尖塔长椅", "City of Tears", "Watcher's Spire"),
            new BenchInfo("Bench_Kings_Station", "Ruins2_08", "RestBench", MapZone.KINGS_STATION, "泪水之城", "国王驿站长椅", "City of Tears", "King's Station"),
            new BenchInfo("Bench_Pleasure_House", "Ruins_Bathhouse", "RestBench", MapZone.CITY, "泪水之城", "欢乐之屋温泉长椅", "City of Tears", "Pleasure House"),

            new BenchInfo("Bench_Waterways", "Waterways_02", "RestBench", MapZone.WATERWAYS, "皇家水道", "中心长椅", "Royal Waterways", "Waterways Center"),
            new BenchInfo("Bench_Godhome", "GG_Atrium", "RestBench", MapZone.GODSEEKER_WASTE, "神居", "神居中庭长椅", "Godhome", "Godhome Atrium"),

            new BenchInfo("Bench_Crystal_Dark", "Mines_18", "RestBench", MapZone.MINES, "水晶山峰", "水晶守卫长椅", "Crystal Peak", "Crystal Guardian"),
            new BenchInfo("Bench_Crystal_Main", "Mines_29", "RestBench", MapZone.MINES, "水晶山峰", "暗室入口长椅", "Crystal Peak", "Peak Entrance"),

            new BenchInfo("Bench_Resting_Stag", "RestingGrounds_09", "RestBench", MapZone.RESTING_GROUNDS, "安息之地", "鹿角虫站长椅", "Resting Grounds", "Stag Station"),
            new BenchInfo("Bench_Grey_Mourner", "RestingGrounds_12", "RestBench", MapZone.RESTING_GROUNDS, "安息之地", "灰色哀悼者宅邸长椅", "Resting Grounds", "Grey Mourner"),
            new BenchInfo("Bench_Spirits_Glade", "Room_Tram_RG", "RestBench", MapZone.TRAM_UPPER, "安息之地", "上层电车内长椅", "Resting Grounds", "Upper Tram"),

            new BenchInfo("Bench_Deepnest_Spa", "Deepnest_30", "RestBench", MapZone.DEEPNEST, "深邃巢穴", "温泉长椅", "Deepnest", "Hot Spring"),
            new BenchInfo("Bench_Failed_Tram", "Deepnest_14", "RestBench", MapZone.RUINED_TRAMWAY, "深邃巢穴", "失败电车长椅", "Deepnest", "Failed Tramway"),
            new BenchInfo("Bench_Beasts_Den", "Deepnest_Spider_Town", "RestBench Return", MapZone.BEASTS_DEN, "深邃巢穴", "野兽巢穴长椅", "Deepnest", "Beast's Den"),

            new BenchInfo("Bench_Basin_Toll", "Abyss_18", "RestBench", MapZone.ABYSS, "古老盆地", "收费长椅", "Ancient Basin", "Basin Toll"),
            new BenchInfo("Bench_Hidden_Station", "Abyss_22", "RestBench", MapZone.ABYSS, "古老盆地", "隐藏的驿站长椅", "Ancient Basin", "Hidden Station"),

            new BenchInfo("Bench_Kingdoms_Camp", "Deepnest_East_13", "RestBench", MapZone.OUTSKIRTS, "王国边缘", "营地长椅", "Kingdom's Edge", "Camp Bench"),
            new BenchInfo("Bench_Nailmaster_Oro", "Deepnest_East_06", "RestBench", MapZone.OUTSKIRTS, "王国边缘", "骨钉大师奥罗门外长椅", "Kingdom's Edge", "Nailmaster Oro"),
            new BenchInfo("Bench_Colosseum", "Room_Colosseum_02", "RestBench", MapZone.COLOSSEUM, "王国边缘", "愚人斗兽场地下长椅", "Kingdom's Edge", "Colosseum"),

            new BenchInfo("Bench_Hive", "Hive_01", "RestBench", MapZone.HIVE, "蜂巢", "蜂巢长椅", "The Hive", "Hive Bench"),

            new BenchInfo("Bench_QG_Toll", "Fungus3_50", "RestBench", MapZone.ROYAL_GARDENS, "王后花园", "收费长椅", "Queen's Gardens", "Gardens Toll"),
            new BenchInfo("Bench_QG_Center", "Fungus1_24", "RestBench", MapZone.ROYAL_GARDENS, "王后花园", "温室中部长椅", "Queen's Gardens", "Gardens Center"),
            new BenchInfo("Bench_QG_Stag", "Fungus3_40", "RestBench", MapZone.ROYAL_GARDENS, "王后花园", "鹿角虫站长椅", "Queen's Gardens", "Stag Station"),
        };

        public static readonly Dictionary<string, string> BossScenes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "Crossroads_10", "假骑士 / 失败冠军" },
            { "Crossroads_09", "躁郁的毛里克" },
            { "Crossroads_04", "格鲁兹之母" },
            { "Fungus1_04", "守护者大黄蜂 (一战)" },
            { "Fungus1_20_v02", "复仇蝇之王" },
            { "Fungus1_29", "大型苔藓冲锋者" },
            { "Fungus1_35", "无眼" },
            { "Fungus2_15", "螳螂领主" },
            { "Fungus2_32", "胡长老" },
            { "Ruins1_23", "灵魂战士" },
            { "Ruins1_24", "灵魂大师 / 灵魂暴君" },
            { "Ruins1_31b", "优雅钥匙灵魂战士" },
            { "Ruins2_03", "守望者骑士" },
            { "Ruins2_11", "收藏家" },
            { "Waterways_05", "粪虫防御者" },
            { "Waterways_12", "吸虫之母" },
            { "Mines_18", "水晶守卫" },
            { "Mines_32", "暴怒守卫" },
            { "RestingGrounds_02", "泽若" },
            { "Cliffs_02", "戈布" },
            { "Abyss_19", "残破容器 / 失落近亲" },
            { "Deepnest_32", "诺斯克" },
            { "Deepnest_40", "加利安" },
            { "Deepnest_East_10", "马科斯" },
            { "Deepnest_East_Hornet", "岗哨大黄蜂 (二战)" },
            { "Fungus3_23", "叛徒领主" },
            { "Fungus3_40", "马穆" },
            { "Fungus3_archive_02", "乌姆" },
            { "Hive_05", "蜂巢骑士" },
            { "Grimm_Main_Tent", "格林团长" },
            { "Grimm_Nightmare", "梦魇之王格林" },
            { "Crossroads_47", "黑卵圣殿" },
            { "Room_Final_Boss_Core", "空洞骑士" },
            { "Dream_01_False_Knight", "失败冠军 (梦境)" },
            { "Dream_02_Mage_Lord", "灵魂暴君 (梦境)" },
            { "Dream_03_Infected_Knight", "失落近亲 (梦境)" },
            { "Dream_04_White_Defender", "白色防御者 (梦境)" },
            { "Dream_Mighty_Zote", "灰色王子左特 (梦境)" },
            { "Dream_Final_Boss", "辐光 (梦境)" },
        };

        private static readonly HashSet<string> NonBossGodhomeScenes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "GG_Atrium",
            "GG_Atrium_Roof",
            "GG_Workshop",
            "GG_Waterways",
            "GG_Pipeway",
            "GG_Engine",
            "GG_Engine_Root",
            "GG_Spa",
            "GG_Blue_Room",
            "GG_Land_of_Storms",
            "GG_Unlock_Wastes",
        };

        public static bool IsEligibleBossScene(string sceneName)
        {
            if (string.IsNullOrEmpty(sceneName)) return false;
            if (sceneName.StartsWith("Dream_", StringComparison.OrdinalIgnoreCase)) return true;
            if (sceneName.StartsWith("GG_", StringComparison.OrdinalIgnoreCase))
            {
                return !NonBossGodhomeScenes.Contains(sceneName);
            }
            return BossScenes.ContainsKey(sceneName);
        }

        public static bool IsDreamOrGodhomeBossScene(string sceneName)
        {
            if (string.IsNullOrEmpty(sceneName)) return false;
            if (sceneName.StartsWith("Dream_", StringComparison.OrdinalIgnoreCase)) return true;
            if (sceneName.StartsWith("GG_", StringComparison.OrdinalIgnoreCase) && !NonBossGodhomeScenes.Contains(sceneName)) return true;
            return string.Equals(sceneName, "Grimm_Nightmare", StringComparison.OrdinalIgnoreCase);
        }
    }
}
