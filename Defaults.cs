namespace OcEditor.Server;

/// <summary>与 @oceditor/core model/defaults.ts 一致的默认工程设置。</summary>
public static class ProjectDefaults
{
    public const string SettingsJson = """
        {
          "locale": "zh-CN",
          "theme": "system",
          "fieldDefs": [
            { "id": "fld_realname", "scope": "character", "group": "基础", "label": "本名", "type": "text", "order": 0 },
            { "id": "fld_gender", "scope": "character", "group": "基础", "label": "性别", "type": "text", "order": 1 },
            { "id": "fld_age", "scope": "character", "group": "基础", "label": "年龄", "type": "text", "order": 2 },
            { "id": "fld_birthday", "scope": "character", "group": "基础", "label": "生日", "type": "text", "order": 3 },
            { "id": "fld_height", "scope": "character", "group": "基础", "label": "身高", "type": "text", "order": 4 },
            { "id": "fld_species", "scope": "character", "group": "基础", "label": "种族", "type": "text", "order": 5 },
            { "id": "fld_occupation", "scope": "character", "group": "基础", "label": "职业", "type": "text", "order": 6 },
            { "id": "fld_affiliation", "scope": "character", "group": "基础", "label": "所属", "type": "text", "order": 7 },
            { "id": "fld_appearance", "scope": "character", "group": "形象", "label": "外貌", "type": "longtext", "order": 8 },
            { "id": "fld_personality", "scope": "character", "group": "形象", "label": "性格", "type": "longtext", "order": 9 },
            { "id": "fld_entry_scale", "scope": "worldEntry", "group": "扩展", "label": "规模 / 体量", "type": "text", "order": 0 },
            { "id": "fld_entry_origin", "scope": "worldEntry", "group": "扩展", "label": "起源", "type": "text", "order": 1 }
          ],
          "categories": [
            { "id": "cat_geo", "name": "地理", "color": "teal", "order": 0 },
            { "id": "cat_faction", "name": "势力", "color": "rose", "order": 1 },
            { "id": "cat_race", "name": "种族", "color": "amber", "order": 2 },
            { "id": "cat_magic", "name": "魔法体系", "color": "violet", "order": 3 },
            { "id": "cat_item", "name": "物品", "color": "orange", "order": 4 },
            { "id": "cat_lang", "name": "语言", "color": "sky", "order": 5 },
            { "id": "cat_history", "name": "历史", "color": "stone", "order": 6 },
            { "id": "cat_other", "name": "其他", "color": "slate", "order": 7 }
          ],
          "relationTypes": [
            { "id": "rtp_family", "name": "亲属", "color": "rose", "directed": false, "inverseName": "亲属" },
            { "id": "rtp_friend", "name": "挚友", "color": "sky", "directed": false, "inverseName": "挚友" },
            { "id": "rtp_enemy", "name": "敌对", "color": "red", "directed": false, "inverseName": "敌对" },
            { "id": "rtp_ally", "name": "同盟", "color": "teal", "directed": false, "inverseName": "同盟" },
            { "id": "rtp_mentor", "name": "师徒", "color": "amber", "directed": true, "inverseName": "徒弟" },
            { "id": "rtp_lover", "name": "恋人", "color": "pink", "directed": false, "inverseName": "恋人" },
            { "id": "rtp_superior", "name": "上下级", "color": "violet", "directed": true, "inverseName": "下属" },
            { "id": "rtp_other", "name": "其他", "color": "slate", "directed": false, "inverseName": "其他" }
          ],
          "eras": [
            { "id": "era_primary", "name": "主纪元", "startYear": 0, "color": "stone" }
          ]
        }
        """;
}
