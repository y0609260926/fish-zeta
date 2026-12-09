using System.Text;

namespace FishZeta.Services;

/// <summary>
/// Lightweight, zero-dependency Pinyin initial and fuzzy subsequence matcher
/// for instant CJK + ASCII desktop/fence search.
/// </summary>
public static class PinyinSearchHelper
{
    // Curated mapping covering high-frequency CJK characters (including polyphones)
    // used in Windows filenames, apps, and documents.
    private static readonly Dictionary<char, string> CommonInitials = BuildCommonInitials();

    public static string GetInitials(string text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        var sb = new StringBuilder(text.Length);
        var prevWasSep = true;
        foreach (var ch in text)
        {
            if (ch is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9')
            {
                if (prevWasSep || char.IsUpper(ch))
                    sb.Append(char.ToLowerInvariant(ch));
                prevWasSep = false;
            }
            else if (CommonInitials.TryGetValue(ch, out var py) && py.Length > 0)
            {
                sb.Append(py[0]);
                prevWasSep = true;
            }
            else
            {
                prevWasSep = true;
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// Returns one or more candidate initial strings for polyphone-aware matching.
    /// First entry is always the primary reading; additional variants are generated for polyphones (capped to 8).
    /// </summary>
    public static string[] GetInitialVariants(string text)
    {
        if (string.IsNullOrEmpty(text))
            return [];

        var variants = new List<StringBuilder>(2) { new(text.Length) };
        var prevWasSep = true;
        foreach (var ch in text)
        {
            if (ch is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9')
            {
                if (prevWasSep || char.IsUpper(ch))
                {
                    var lower = char.ToLowerInvariant(ch);
                    for (var i = 0; i < variants.Count; i++)
                        variants[i].Append(lower);
                }
                prevWasSep = false;
            }
            else if (CommonInitials.TryGetValue(ch, out var py) && py.Length > 0)
            {
                if (py.Length == 1 || variants.Count >= 8)
                {
                    for (var i = 0; i < variants.Count; i++)
                        variants[i].Append(py[0]);
                }
                else
                {
                    var baseCount = variants.Count;
                    for (var r = 1; r < py.Length && variants.Count < 8; r++)
                    {
                        for (var i = 0; i < baseCount && variants.Count < 8; i++)
                        {
                            var clone = new StringBuilder(variants[i].ToString());
                            clone.Append(py[r]);
                            variants.Add(clone);
                        }
                    }
                    for (var i = 0; i < baseCount; i++)
                        variants[i].Append(py[0]);
                }
                prevWasSep = true;
            }
            else
            {
                prevWasSep = true;
            }
        }

        var result = new string[variants.Count];
        for (var i = 0; i < variants.Count; i++)
            result[i] = variants[i].ToString();
        return result;
    }

    public static int ScoreMatch(string target, string query)
    {
        if (string.IsNullOrWhiteSpace(target) || string.IsNullOrWhiteSpace(query))
            return 0;

        if (target.StartsWith(query, StringComparison.OrdinalIgnoreCase))
            return 100;

        if (target.Contains(query, StringComparison.OrdinalIgnoreCase))
            return 65;

        return ScoreMatchWithPrecomputed(target, GetInitialVariants(target), query);
    }

    public static int ScoreMatch(string target, string[] precomputedInitialVariants, string query)
    {
        if (string.IsNullOrWhiteSpace(target) || string.IsNullOrWhiteSpace(query))
            return 0;

        if (target.StartsWith(query, StringComparison.OrdinalIgnoreCase))
            return 100;

        if (target.Contains(query, StringComparison.OrdinalIgnoreCase))
            return 65;

        return ScoreMatchWithPrecomputed(target, precomputedInitialVariants, query);
    }

    private static int ScoreMatchWithPrecomputed(string target, string[] initialVariants, string query)
    {
        var best = 0;
        for (var i = 0; i < initialVariants.Length; i++)
        {
            var initials = initialVariants[i];
            if (initials.Length == 0)
                continue;
            if (initials.StartsWith(query, StringComparison.OrdinalIgnoreCase))
                return 55;
            if (initials.Contains(query, StringComparison.OrdinalIgnoreCase) && best < 45)
                best = 45;
        }

        if (best > 0)
            return best;

        if (IsFuzzySubsequence(target, query))
            return 35;

        for (var i = 0; i < initialVariants.Length; i++)
        {
            var initials = initialVariants[i];
            if (initials.Length > 0 && IsFuzzySubsequence(initials, query))
                return 30;
        }

        return 0;
    }

    public static bool IsFuzzySubsequence(string text, string query)
    {
        var qi = 0;
        for (var ti = 0; ti < text.Length && qi < query.Length; ti++)
        {
            if (char.ToLowerInvariant(text[ti]) == char.ToLowerInvariant(query[qi]))
                qi++;
        }
        return qi == query.Length;
    }

    private static Dictionary<char, string> BuildCommonInitials()
    {
        var map = new Dictionary<char, string>(2048);

        void Add(char initial, string chars)
        {
            var s = initial.ToString();
            foreach (var c in chars)
            {
                if (map.TryGetValue(c, out var existing))
                {
                    if (!existing.Contains(initial))
                        map[c] = existing + initial;
                }
                else
                {
                    map[c] = s;
                }
            }
        }

        Add('a', "啊阿安按暗案爱艾奥澳");
        Add('b', "八把吧白百班版半办帮包保报备背本比笔必边编变标表别宾冰并播博步部不布哔簿榜泵");
        Add('c', "才材财采菜参餐残仓藏操草册测层查茶察差拆产长常场厂超朝车彻沉陈称成城程承吃持尺赤充冲虫重出初除楚处传窗创春词此次从粗促存错插槽");
        Add('d', "大达打代带待单担丹但弹当党档刀导岛倒到道得德的灯登等低底地第点电店垫掉调丁顶定订东冬懂动都斗读独度渡短段断对队顿多朵钉抖滴");
        Add('e', "额恶俄而儿尔耳二饿鹅");
        Add('f', "发法番翻凡反返范犯方防房访放飞非肥费分份纷粉风封丰峰锋逢凤佛否夫服福府辅付负妇附复副富");
        Add('g', "该改概盖干甘杆感敢刚钢纲岗港高搞告哥歌格革隔个各给根跟更工公功功供宫共贡购够构估古股骨鼓固故顾挂关观官冠馆管贯惯光广归规硅鬼贵国果过狗稿");
        Add('h', "哈海害含寒汉汗行航毫豪好号合何和河核盒贺黑很恨恒横衡红宏洪虹候后厚呼忽胡湖虎护互户花华滑画划化话怀坏欢还环换缓黄皇回会汇绘惠混活火伙或货获");
        Add('j', "机鸡积基激及吉级即极急集疾己几挤给纪记技季既继寄加家嘉佳夹甲假价架驾间监坚兼肩艰检简减剪见件建健剑渐江将姜奖讲降交教较校叫接节结杰洁解姐界借介戒届今金津斤紧锦仅尽进近禁京经精惊景警净竞境静镜纠九久酒旧就救居局菊举矩句具剧据距聚卷决绝觉军君均截辑剪");
        Add('k', "卡开凯刊看康抗考烤靠科颗可克刻客课肯空孔控口扣苦库酷夸跨块快宽款框况亏矿困扩");
        Add('l', "拉啦来蓝栏兰览懒浪朗劳老乐雷累类冷离黎礼李里理力历立丽利例粒连联廉脸练链良凉梁粮两亮量聊疗料列烈裂林临邻零龄领令另流留刘龙楼漏露陆录鹿路旅律绿虑率略轮论罗逻螺络落哩浏览雷链");
        Add('m', "妈麻马码吗买麦卖满慢漫忙盲猫毛矛贸帽貌么没枚眉梅媒煤每美妹门们梦迷米密秘免勉面苗描秒妙民敏名明鸣命摸模膜磨魔末莫墨默谋某母木目幕牧");
        Add('n', "拿哪那纳乃奶耐男南难脑闹呢内嫩能尼泥你拟逆年念娘鸟尿宁凝牛扭农浓弄奴努女暖挪诺");
        Add('o', "欧偶");
        Add('p', "爬怕拍排牌派攀盘判盼旁胖抛跑泡陪培赔配佩喷盆朋棚碰批披皮疲脾匹辟偏片骗飘票拼贫品聘平评凭屏瓶坡泼颇破扑铺普谱频盘");
        Add('q', "七妻期欺漆齐其奇棋骑旗企启起气弃汽器恰洽千迁签牵铅谦钱前潜浅欠枪强墙抢悄桥乔侨巧切且亲侵秦琴勤青轻倾清情晴请庆穷秋丘求球区曲驱屈趋取去趣圈全权泉拳劝缺却确群企");
        Add('r', "然燃染让饶扰绕热人仁忍认任仍日荣融容溶肉如儒乳入软锐瑞润若弱");
        Add('s', "撒洒萨塞赛三伞散桑丧扫色森杀沙纱砂傻啥筛晒山删杉衫闪陕善扇伤商赏上尚烧稍少哨社设涉摄射申伸身深神审沈慎升生声牲胜圣师诗施狮湿十石时识实食史使始士氏世市示式事侍势试视饰室是适释收手守首寿受兽售授瘦书殊叔舒疏输熟暑署属鼠术束述树竖数刷耍衰摔率双爽谁水税睡顺说丝司私思斯死四寺似松送宋搜苏俗素速宿诉塑酸算虽随岁碎孙损缩所索锁");
        Add('t', "他她它塔踏台抬太态泰谈坛弹坦叹探碳汤唐堂糖躺趟涛逃桃陶淘讨套特腾疼梯提题体替天添田甜条调挑跳贴铁厅听停庭挺通同铜童统痛偷头投透突图徒涂土吐兔团推退吞托拖脱妥拓淘");
        Add('w', "挖哇瓦歪外弯湾玩顽完晚碗万汪亡王网往忘旺望危威微为围违唯维伟伪尾纬委卫未位味胃谓慰温文闻纹稳问翁窝我卧握乌污屋无吴五午武舞务物误悟雾微");
        Add('x', "西希吸昔析惜息悉稀溪锡习席袭洗喜戏系细隙瞎峡狭下夏吓仙先纤鲜闲弦贤咸显险现县限线宪陷献乡香相箱详祥想响享向巷项象像消萧销小晓笑效校协邪胁斜谐写泄卸谢心辛欣新薪信兴星刑行形型醒姓性幸胸兄雄熊休修羞宿秀袖绣虚需须徐许序叙绪续宣悬旋选学雪血寻巡询循训讯迅携虾渲");
        Add('y', "压呀鸦押鸭牙芽崖哑雅亚烟淹延严言岩沿炎研盐颜眼演厌宴艳验央扬羊阳杨洋养氧样邀腰摇遥咬药要耀爷也冶野业叶页夜液一衣医依仪宜遗移疑乙已以椅艺亿忆义议亦异译易疫益意毅翼因阴音银引饮隐印应英鹰迎盈营蝇影硬映拥永泳勇用优忧悠尤由邮油游友有又右幼诱于予余鱼娱渔与宇羽雨语玉育狱欲遇预域御愈元园员原圆源远院愿约月悦阅越云匀允运晕韵映");
        Add('z', "杂灾栽载再在咱暂赞脏葬藏遭糟早枣澡造噪燥责择则泽贼怎增赠扎渣闸炸摘宅窄债沾粘展占战站张章掌涨丈帐账障招找召照罩遮折哲者这浙珍真针诊阵振镇震争征挣睁整正证政症之支汁芝知织肢脂值职植止只旨址纸指至志制质治致置智中忠终钟种肿重周洲粥轴宙昼朱珠株诸猪竹逐主煮助住注驻柱祝著筑抓专砖转赚庄装壮状追准桌捉卓资姿滋子紫字自宗综总纵走租足族阻组祖钻嘴最罪醉尊遵昨左作坐座做帧栈");

        return map;
    }
}
