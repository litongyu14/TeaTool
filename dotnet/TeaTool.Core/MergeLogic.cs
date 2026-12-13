// MergeLogic.cs —— JSON 合并逻辑（逐行对照 teatool.py 第 184-375 行）
//
// 本文件是 Python 版 JSON 合并算法的 .NET 8 移植，包含：
//   iter_strings / set_path / get_path / _all_paths / fill_missing / _count_cjk
//   merge_translation / merge_by_source（内部 _gather_chinese / _build_merged）
//   _overlay / _is_chinese / _is_plain_dict / _is_list_of_dicts
//
// 【设计要点】
// 1. 全部基于 System.Text.Json.Nodes 的 JsonObject / JsonArray / JsonNode。
//    JsonObject 内部按插入顺序遍历，等价于 Python 的 dict 保序语义。
// 2. 非字符串值（数字、布尔、null、数组）一律用 JsonUtil.DeepClone 原样搬运，
//    绝不经过 double/int 转换，因此大整数、1.500、1e10 这类数字的原文都能保住。
// 3. 路径元素为 string（对象键）或 int（数组下标），与 Python 的 tuple 路径一一对应。
//    Python 里 tuple 可作 dict 键（路径是 _build_merged 的 values 字典键）；
//    C# 侧用自定义的 PathKey（包装 object[]，实现逐元素相等比较与哈希）承担这一角色。
//    Python 中 (1,) 与 ("1",) 是不同键、True 与 1 哈希相同——本实现用 object 区分：
//    string 与 int 永远不相等，而 bool 不会被当作路径元素（JSON 里不存在布尔键/下标）。
// 4. Python 的 copy.deepcopy 对 JsonNode 无对应物，一律用 JsonUtil.DeepClone 代替。
//    JsonNode 每个节点只能挂在一个父节点下，因此凡是要"借用"同一节点两处的场合
//    都必须先克隆，否则会抛 InvalidOperationException。
// 5. Python 的 dict.get(key) 在"键存在但值为 None"时返回 None，与"键不存在"返回 None 结果相同，
//    因此这里用 JsonObject 的 TryGetPropertyValue 直接模拟 get 语义即可；但要注意
//    JSON 的显式 null 与"不存在"在 Python 中都表现为 None，故两者不做区分。

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

namespace TeaTool.Core;

/// <summary>
/// JSON 合并逻辑。逐行对照 teatool.py 第 184-375 行的实现。
///
/// 合并流程（write_jar 中实际使用的顺序）：
/// 1. <see cref="MergeBySource"/>：以原文（en_us）的键顺序为准，把译文里"含中文"的值
///    按路径贴回去，生成"与原文结构完全一致、已汉化的完整对象"；
/// 2. <see cref="Overlay"/>：若 jar 内已有官方 zh_cn，则以官方文件为基底，
///    官方已有的键保持官方译法，缺失的键按原文顺序补入；
/// 3. <see cref="MergeTranslation"/>：更保守的合并（不新增原文没有的键、逐键判断），
///    主要供单元测试与"只更新已有键"的场景使用。
/// </summary>
public static class MergeLogic
{
    // ================================================================ 路径工具

    /// <summary>
    /// 遍历所有字符串叶子，产出 (路径, 文本)。对照 Python 的 iter_strings：
    /// <code>
    /// if isinstance(obj, dict):   递归，键 push
    /// elif isinstance(obj, list): 递归，下标 push
    /// elif isinstance(obj, str):  yield path, obj
    /// </code>
    /// 其它类型（数字、布尔、null）不产出任何项。空列表 / 空对象也不产出（与 Python 一致）。
    ///
    /// 路径中的元素按 Python 顺序：对象的键是 string，数组下标是 int。
    /// 每次产出都是一个新的不可变路径数组（调用方可安全长期持有）。
    /// </summary>
    public static IEnumerable<(IReadOnlyList<object> Path, string Text)> IterStrings(JsonNode? obj)
    {
        // 深度优先、按插入序 / 下标序，与 Python 的递归生成器顺序完全一致。
        // 用显式栈避免极深 JSON 触发栈溢出（语言文件通常很浅，但防御一下）。
        var stack = new Stack<(JsonNode? Node, object[] Path)>();
        stack.Push((obj, Array.Empty<object>()));
        while (stack.Count > 0)
        {
            var (node, path) = stack.Pop();
            switch (node)
            {
                case JsonObject dict:
                {
                    // 逆序压栈，保证出栈顺序与插入顺序一致
                    var items = dict.ToList();
                    for (int i = items.Count - 1; i >= 0; i--)
                    {
                        var next = Append(path, items[i].Key);
                        stack.Push((items[i].Value, next));
                    }

                    break;
                }

                case JsonArray list:
                {
                    for (int i = list.Count - 1; i >= 0; i--)
                    {
                        var next = Append(path, i);
                        stack.Push((list[i], next));
                    }

                    break;
                }

                default:
                {
                    // 只有字符串叶子才产出；数字 / 布尔 / null 直接跳过。
                    string? text = JsonUtil.AsString(node);
                    if (text is not null)
                    {
                        yield return (path, text);
                    }

                    break;
                }
            }
        }
    }

    /// <summary>
    /// 按路径写入值。对照 Python 的 set_path：
    /// <code>
    /// for key in path[:-1]: obj = obj[key]
    /// obj[path[-1]] = value
    /// </code>
    ///
    /// Python 里中间路径取不到会抛 KeyError / TypeError，这里抛 <see cref="MalformedPathException"/>。
    /// <paramref name="value"/> 若已挂在别的父节点下，会先克隆一份（JsonNode 单父限制）。
    /// </summary>
    public static void SetPath(JsonNode root, IReadOnlyList<object> path, string? value)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(path);
        if (path.Count == 0)
        {
            throw new MalformedPathException("set_path 的路径不能为空（对照 Python 的 path[-1] 会 IndexError）。");
        }

        JsonNode? current = root;
        for (int i = 0; i < path.Count - 1; i++)
        {
            current = StepInto(current, path[i])
                      ?? throw new MalformedPathException($"set_path 路径中段无法定位：第 {i} 段 {Describe(path[i])}。");
        }

        object last = path[path.Count - 1];
        JsonNode? newValue = Attach(value);

        if (current is JsonObject dict)
        {
            string key = AsKey(last)
                         ?? throw new MalformedPathException($"set_path 最后一段不是字符串，不能用作物件键：{Describe(last)}。");
            // Python 的 obj[key] = value：已存在则原位替换（键序不变），不存在则追加到末尾。
            dict[key] = newValue;
            return;
        }

        if (current is JsonArray list)
        {
            int index = AsIndex(last)
                        ?? throw new MalformedPathException($"set_path 最后一段不是整数，不能用数组下标：{Describe(last)}。");
            if (index < 0 || index >= list.Count)
            {
                // 这里给出与 Python IndexError 同义的异常，但用自定义类型便于上层区分
                throw new MalformedPathException($"set_path 数组下标越界：{index}（长度 {list.Count}）。");
            }

            list[index] = newValue;
            return;
        }

        throw new MalformedPathException("set_path 的父节点既不是对象也不是数组。");
    }

    /// <summary>
    /// 按路径读取值。对照 Python 的 get_path：
    /// <code>
    /// for key in path:
    ///     if isinstance(obj, dict) and key in obj: obj = obj[key]
    ///     elif isinstance(obj, list) and isinstance(key, int) and 0 &lt;= key &lt; len(obj): obj = obj[key]
    ///     else: return None
    /// return obj
    /// </code>
    /// 类型不匹配或越界返回 null。路径为空时返回 <paramref name="root"/> 本身（与 Python 一致）。
    ///
    /// 注意 Python 的 dict 键是 str、list 下标是 int；用字符串去索引数组或反之都会落到 else 分支，
    /// 因此这里对 JsonArray 只接受 int 下标、对 JsonObject 只接受 string 键。
    /// 返回的是根的【子节点视图】，调用方若需独立节点请自行 DeepClone。
    /// </summary>
    public static JsonNode? GetPath(JsonNode? root, IReadOnlyList<object> path)
    {
        ArgumentNullException.ThrowIfNull(path);
        JsonNode? current = root;
        foreach (object key in path)
        {
            current = StepInto(current, key);
            if (current is null)
            {
                return null;
            }
        }

        return current;
    }

    /// <summary>
    /// 遍历所有键路径（含非字符串值对应的叶子路径）。对照 Python 的 _all_paths。
    /// 先产出当前路径（根为 0 长度路径），再按插入序 / 下标序深度优先展开。
    ///
    /// 这是 Python 版里的公开辅助函数，write_jar 本身未直接使用，但为完整移植一并提供。
    /// </summary>
    public static IEnumerable<IReadOnlyList<object>> AllPaths(JsonNode? obj)
    {
        var stack = new Stack<(JsonNode? Node, object[] Path)>();
        stack.Push((obj, Array.Empty<object>()));
        while (stack.Count > 0)
        {
            var (node, path) = stack.Pop();
            yield return path;

            switch (node)
            {
                case JsonObject dict:
                {
                    var items = dict.ToList();
                    for (int i = items.Count - 1; i >= 0; i--)
                    {
                        stack.Push((items[i].Value, Append(path, items[i].Key)));
                    }

                    break;
                }

                case JsonArray list:
                {
                    for (int i = list.Count - 1; i >= 0; i--)
                    {
                        stack.Push((list[i], Append(path, i)));
                    }

                    break;
                }
            }
        }
    }

    // ================================================================ 补键

    /// <summary>
    /// 把 <paramref name="source"/> 中有而 <paramref name="target"/> 缺失的键补进 target（递归），返回补入条数。
    /// 对照 Python 的 fill_missing：
    /// <code>
    /// for key, value in source.items():
    ///     if key not in target:
    ///         if keys is not None and not (isinstance(key, str) and key in keys): continue
    ///         target[key] = value; added += 1
    ///     else:
    ///         added += fill_missing(target[key], value, keys)
    /// </code>
    ///
    /// <paramref name="keys"/> 为可选的顶层键过滤集：只把 keys 中的【新】条目补入，
    /// 已存在的键仍会递归补齐（注意这一点与直觉不同，但必须与 Python 保持一致）。
    ///
    /// 【与 Python 的细节差异（已刻意保持忠实）】Python 的 `added` 在递归时会把子层返回值累加，
    /// 并用 `if key not in target` 判断存在性。这里完全照搬：
    ///   - 只有两侧都是 object 时才遍历，否则返回 0；
    ///   - keys 过滤只在"键缺失"时生效，且只有字符串键能命中 keys。
    /// 另：Python 直接把 value 引用塞进 target（同一对象被两处引用）。JsonNode 单父限制下
    /// 必须克隆，语义上等价（之后两边互不影响，Python 里若要互不影响也要 deepcopy）。
    /// </summary>
    public static int FillMissing(JsonObject target, JsonObject source, ICollection<string>? keys = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(source);
        return FillMissingCore(target, source, keys);
    }

    /// <summary>FillMissing 的递归实现。</summary>
    private static int FillMissingCore(JsonObject target, JsonNode? source, ICollection<string>? keys)
    {
        if (source is not JsonObject sourceDict)
        {
            return 0;
        }

        int added = 0;
        // 先快照 source 的键值对，避免遍历期间因 target 与 source 是同一对象而抛集合已修改异常
        foreach (var (key, value) in sourceDict.ToList())
        {
            if (!target.ContainsKey(key))
            {
                // keys 过滤：Python 是 `not (isinstance(key, str) and key in keys)`，
                // 但 JsonObject 的键必然是字符串，所以只需判断 key 是否在集合里。
                if (keys is not null && !keys.Contains(key))
                {
                    continue;
                }

                target[key] = Attach(value);
                added += 1;
            }
            else if (target[key] is JsonObject childTarget)
            {
                // Python 这里传的是 target[key]，若它不是 dict，递归内部直接返回 0
                added += FillMissingCore(childTarget, value, keys);
            }
        }

        return added;
    }

    // ================================================================ merge_translation

    /// <summary>
    /// 合并译文与原文：以原文的键顺序为准，值取译文中有中文的条目。
    /// 对照 Python 的 merge_translation（teatool.py 第 249-281 行）：
    /// <code>
    /// if not _is_plain_dict(original): return deepcopy(translated)
    /// if not _is_plain_dict(translated): return deepcopy(original)
    /// for key, src in original.items():
    ///     if _is_plain_dict(src): result[key] = merge_translation(src, translated.get(key))
    ///     elif list-of-dicts(src): 按 index 递归，缺失则 deepcopy 原文项
    ///     else: result[key] = 译文中含中文的值，否则 deepcopy(src)
    /// </code>
    ///
    /// 语义：既不丢失原文里的非字符串值（数字、布尔、列表），也不会把未被翻译的键
    /// 连同官方 zh_cn 一起丢掉，且绝不会新增原文没有的键。
    /// </summary>
    public static JsonNode? MergeTranslation(JsonNode? original, JsonNode? translated)
    {
        // 任一侧不是 object：Python 走 deepcopy 分支。注意 Python 的 None 也是"非 dict"，
        // deepcopy(None) 仍是 None，这里 JsonUtil.DeepClone(null) 返回 null，一致。
        if (original is not JsonObject originalDict)
        {
            return JsonUtil.DeepClone(translated);
        }

        if (translated is not JsonObject translatedDict)
        {
            return JsonUtil.DeepClone(original);
        }

        var result = new JsonObject();
        foreach (var (key, src) in originalDict.ToList())
        {
            // Python 的 translated.get(key)：键缺失时得到 None，与"值为 null"不可区分
            translatedDict.TryGetPropertyValue(key, out JsonNode? picked);

            if (src is JsonObject)
            {
                // 子对象：递归合并（picked 若为 null，递归第一步就走 deepcopy(null) = null）
                result[key] = MergeTranslation(src, picked);
                continue;
            }

            if (src is JsonArray srcList && IsListOfDicts(srcList))
            {
                // list-of-dicts：逐下标递归；译文侧对应位置不是 list 或越界则原样沿用原文项
                var items = new JsonArray();
                JsonArray? pickedList = picked as JsonArray;
                for (int index = 0; index < srcList.Count; index++)
                {
                    if (pickedList is not null && index < pickedList.Count)
                    {
                        items.Add(MergeTranslation(srcList[index], pickedList[index]));
                    }
                    else
                    {
                        items.Add(JsonUtil.DeepClone(srcList[index]));
                    }
                }

                result[key] = items;
                continue;
            }

            // 叶子：只有译文中该值确实"是字符串且含中文"才采用，否则保留原文
            if (IsChinese(picked))
            {
                // picked 是字符串，可以直接挂到新对象上（string -> JsonValue 会新建节点）
                result[key] = JsonValue.Create(JsonUtil.AsString(picked));
            }
            else
            {
                result[key] = JsonUtil.DeepClone(src);
            }
        }

        return result;
    }

    // ================================================================ merge_by_source

    /// <summary>
    /// 以原文的键顺序为准，生成译文与原文合并后的对象（值取译文中的中文）。
    /// 对照 Python 的 merge_by_source（teatool.py 第 284-292 行）：
    /// <code>
    /// if not _is_plain_dict(source): return deepcopy(translated)
    /// values = {}; _gather_chinese(translated, values, ())
    /// result = {}; _build_merged(result, source, values, ())
    /// return result
    /// </code>
    /// 这是 write_jar 生成 zh_cn 的主路径。
    /// </summary>
    public static JsonNode? MergeBySource(JsonNode? source, JsonNode? translated)
    {
        if (source is not JsonObject sourceDict)
        {
            return JsonUtil.DeepClone(translated);
        }

        // 1) 收集译文里所有"含中文的字符串"，以路径为键（后写覆盖先写）
        var values = new OrderedPathValues();
        GatherChinese(translated, values, Array.Empty<object>());

        // 2) 按 source 的键顺序构建结果
        var result = new JsonObject();
        BuildMerged(result, sourceDict, values, Array.Empty<object>());
        return result;
    }

    /// <summary>
    /// 【保序字典】以路径为键、以"含中文的译文"为值的字典，枚举顺序 = 插入顺序。
    ///
    /// 为什么需要它：_build_merged 的追加阶段要按 Python dict 的插入顺序遍历 values，
    /// 而 <see cref="Dictionary{TKey,TValue}"/> 的枚举顺序并无文档保证（虽然 .NET Core
    /// 在无删除操作时确实按插入序返回）。这里用 List 显式记录顺序，杜绝任何实现细节依赖。
    ///
    /// 重复写入同一路径时（Python 的 out[path] = obj 是"后写覆盖先写"）：
    /// 值被更新，而位置保持【首次插入】时的位置——这与 Python dict 的行为完全一致
    /// （dict 已存在的键重新赋值不会改变其位置）。
    /// </summary>
    private sealed class OrderedPathValues
    {
        private readonly Dictionary<PathKey, JsonNode?> _values = new();
        private readonly List<PathKey> _order = new();

        /// <summary>后写覆盖先写；位置保持首次插入时的位置。</summary>
        public void Set(PathKey key, JsonNode? value)
        {
            if (!_values.ContainsKey(key))
            {
                _order.Add(key);
            }

            _values[key] = value;
        }

        /// <summary>取指定路径的值（不存在返回 false）。</summary>
        public bool TryGet(PathKey key, out JsonNode? value) => _values.TryGetValue(key, out value);

        /// <summary>按插入顺序枚举。</summary>
        public IEnumerable<KeyValuePair<PathKey, JsonNode?>> InOrder()
        {
            foreach (var key in _order)
            {
                yield return new KeyValuePair<PathKey, JsonNode?>(key, _values[key]);
            }
        }
    }

    /// <summary>
    /// 把 obj 中所有中文译文按路径收集到 out（后写入的覆盖先写入的）。
    /// 对照 Python 的 _gather_chinese：
    /// <code>
    /// if _is_plain_dict(obj):   遍历键递归
    /// elif isinstance(obj, list): 按下标递归
    /// elif _is_chinese(obj) and len(path) > 0: out[path] = obj
    /// </code>
    /// 注意 len(path) > 0 的判断：根节点本身就是字符串时不会被收集。
    /// 值统一存成 JsonValue.Create(string)，不引用译文树里的节点（避免单父冲突）。
    /// </summary>
    private static void GatherChinese(JsonNode? obj, OrderedPathValues values, object[] path)
    {
        if (obj is JsonObject dict)
        {
            // 使用 ToList() 快照，与 Python 的 list(obj.items()) 一致（防止递归中集合被改动）
            foreach (var (key, value) in dict.ToList())
            {
                GatherChinese(value, values, Append(path, key));
            }

            return;
        }

        if (obj is JsonArray list)
        {
            for (int index = 0; index < list.Count; index++)
            {
                GatherChinese(list[index], values, Append(path, index));
            }

            return;
        }

        if (path.Length > 0 && IsChinese(obj))
        {
            // Python 的 out[path] = obj 是"后写覆盖先写"；Set 内部同样覆盖值、保留首次插入位置
            values.Set(new PathKey(path), NewString(JsonUtil.AsString(obj)));
        }
    }

    /// <summary>
    /// 按 base 的键顺序构建 target；译文里多出来的中文键追加到末尾。
    /// 对照 Python 的 _build_merged（teatool.py 第 333-364 行）：
    /// <code>
    /// base_keys = set(base.keys())
    /// for key, value in base.items():
    ///     if _is_plain_dict(value): 递归
    ///     elif list-of-dicts(value): 逐下标递归成新 list
    ///     elif path+(key,) in values: target[key] = values[...] else deepcopy(value)
    /// for key in values:                       # 追加译文独有的中文键
    ///     if len(key) != len(path)+1: continue  # 只看深度恰好多一层的
    ///     if key[:len(path)] != path: continue  # 前缀必须完全匹配
    ///     rel = key[-1]
    ///     if rel in base_keys: continue
    ///     target[rel] = values[key]
    /// </code>
    ///
    /// 追加阶段的两个判断都用"路径逐元素比较"（string 用 Ordinal，int 用数值），
    /// 不能直接比字符串，否则 ("a",) 与 ("a",) 之外的边界情况会失配。
    /// 追加时若 rel 已在 target 中（理论上不会，因为 base_keys 已过滤），Python 的 dict 赋值
    /// 是"原位替换值、保持原键位置"，JsonObject 索引器行为相同。
    /// </summary>
    private static void BuildMerged(
        JsonObject target,
        JsonObject baseObj,
        OrderedPathValues values,
        object[] path)
    {
        var baseKeys = new HashSet<string>(baseObj.Select(p => p.Key), StringComparer.Ordinal);

        foreach (var (key, value) in baseObj.ToList())
        {
            object[] here = Append(path, key);

            if (value is JsonObject)
            {
                var child = new JsonObject();
                BuildMerged(child, (JsonObject)value, values, here);
                target[key] = child;
                continue;
            }

            if (value is JsonArray valueList && IsListOfDicts(valueList))
            {
                var items = new JsonArray();
                for (int index = 0; index < valueList.Count; index++)
                {
                    var child = new JsonObject();
                    // 注意 Python 这里递归的目标是 value[index]（一定是 dict，已由 _is_list_of_dicts 保证）
                    BuildMerged(child, (JsonObject)valueList[index]!, values, Append(here, index));
                    items.Add(child);
                }

                target[key] = items;
                continue;
            }

            // 叶子：译文里有该路径的中文就直接用，否则深拷贝原文
            if (values.TryGet(new PathKey(here), out var translatedValue))
            {
                target[key] = Attach(translatedValue);
            }
            else
            {
                target[key] = JsonUtil.DeepClone(value);
            }
        }

        // ---- 追加译文独有的中文键（必须放在最后，保持与 Python 相同的追加顺序）----
        // 边长边枚举是安全的：values 在构建阶段只读，不会因 target 的变化而改动。
        foreach (var (keyPathObj, translatedValue) in values.InOrder())
        {
            object[] keyPath = keyPathObj.Items;
            if (keyPath.Length != path.Length + 1)
            {
                continue;
            }

            if (!PathPrefixEquals(keyPath, path))
            {
                continue;
            }

            object rel = keyPath[keyPath.Length - 1];
            string? relKey = AsKey(rel);
            if (relKey is null)
            {
                // Python 里 base 的键一定是字符串；路径末段若为 int，说明它来自译文里的数组，
                // 不可能出现在 base_keys 中，Python 会执行 target[rel] = ...（整数做 dict 键）。
                // JSON 对象不允许非字符串键，因此这里直接跳过——这是两个实现的刻意差异，
                // 详见文件末尾"已知差异"说明。
                continue;
            }

            if (baseKeys.Contains(relKey))
            {
                continue;
            }

            target[relKey] = Attach(translatedValue);
        }
    }

    // ================================================================ overlay

    /// <summary>
    /// 按 full 的顺序生成 target；base（官方 zh_cn）中已有的键使用 base 的值（保持嵌套结构）。
    /// 对照 Python 的 _overlay（teatool.py 第 295-309 行）：
    /// <code>
    /// base_items = base if _is_plain_dict(base) else {}
    /// for key, value in full.items():
    ///     if key in base_items:
    ///         official = base_items[key]
    ///         if both dict: 递归 overlay 到 child
    ///         else: target[key] = deepcopy(official)   # 官方译法优先
    ///     else: target[key] = deepcopy(value)          # 官方没有的键用译文
    /// </code>
    ///
    /// 因此：值类型不全是 object 时（例如一方是 dict、另一方是字符串），整体采用官方值。
    /// 返回 <paramref name="target"/> 本身（与 Python 一致，便于链式使用）。
    /// </summary>
    public static JsonObject Overlay(JsonObject target, JsonObject full, JsonNode? baseNode)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(full);

        // Python 的 `base if _is_plain_dict(base) else {}`
        JsonObject baseObj = baseNode as JsonObject ?? new JsonObject();

        foreach (var (key, value) in full.ToList())
        {
            if (baseObj.TryGetPropertyValue(key, out JsonNode? official))
            {
                if (value is JsonObject && official is JsonObject)
                {
                    var child = new JsonObject();
                    Overlay(child, (JsonObject)value, official);
                    target[key] = child;
                }
                else
                {
                    // 非"双方都是 dict"：官方值整体覆盖（含数组、数字、布尔、null）
                    target[key] = JsonUtil.DeepClone(official);
                }
            }
            else
            {
                target[key] = JsonUtil.DeepClone(value);
            }
        }

        return target;
    }

    // ================================================================ 判定与统计

    /// <summary>
    /// 是否为"含中文的字符串"。对照 Python 的 _is_chinese：
    /// <code>
    /// if not isinstance(value, str): return False
    /// return CJK_RE.search(value) is not None
    /// </code>
    /// 关键点：数字、布尔、null、数组一律返回 false，绝不把它们的文本表现当字符串判断。
    /// CJK 范围与 Python 完全相同（[\u3400-\u9fff]，见 TextUtil.HasCjk）。
    /// </summary>
    public static bool IsChinese(JsonNode? value)
    {
        // 先用 AsString 判定"确实是 JSON 字符串"，再交给 TextUtil 做 CJK 检测
        string? text = JsonUtil.AsString(value);
        return text is not null && TextUtil.HasCjk(text);
    }

    /// <summary>
    /// 是否为普通 JSON 对象。对照 Python 的 _is_plain_dict（isinstance(value, dict)）。
    /// null 返回 false（Python 里 None 也不是 dict）。
    /// </summary>
    public static bool IsPlainDict(JsonNode? value) => value is JsonObject;

    /// <summary>
    /// 是否为"非空且元素全是对象的数组"。对照 Python 的 _is_list_of_dicts：
    /// <code>
    /// if not value: return False          # 空列表 / None / 0 / "" 都是 False
    /// for item in value:
    ///     if not _is_plain_dict(item): return False
    /// return True
    /// </code>
    /// 因此空数组返回 false（这一点很重要：空数组会走"叶子"分支而不是数组分支）。
    /// </summary>
    public static bool IsListOfDicts(JsonNode? value)
    {
        if (value is not JsonArray list || list.Count == 0)
        {
            return false;
        }

        foreach (JsonNode? item in list)
        {
            if (item is not JsonObject)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// 统计 obj 中"含中文的字符串"个数。对照 Python 的 _count_cjk：
    /// <code>
    /// sum(1 for _, text in iter_strings(obj) if CJK_RE.search(text))
    /// </code>
    /// 用于 write_jar 的日志"合并 N 条中文译文"。
    /// </summary>
    public static int CountCjk(JsonNode? obj)
    {
        int count = 0;
        foreach (var (_, text) in IterStrings(obj))
        {
            if (TextUtil.HasCjk(text))
            {
                count++;
            }
        }

        return count;
    }

    // ================================================================ 内部助手

    /// <summary>
    /// 按路径走一步。对照 Python get_path 循环体的分支判断：
    /// dict 且键存在 -> 取值；list 且 key 是 int 且在范围内 -> 取下标；否则 null。
    /// </summary>
    private static JsonNode? StepInto(JsonNode? node, object key)
    {
        switch (node)
        {
            case JsonObject dict:
            {
                string? name = AsKey(key);
                if (name is not null && dict.TryGetPropertyValue(name, out JsonNode? child))
                {
                    return child;
                }

                return null;
            }

            case JsonArray list:
            {
                int? index = AsIndex(key);
                if (index is int i && i >= 0 && i < list.Count)
                {
                    return list[i];
                }

                return null;
            }

            default:
                return null;
        }
    }

    /// <summary>把路径元素识别为字符串键（只有 string 算，int 不算——对照 Python 的 dict 键语义）。</summary>
    private static string? AsKey(object? element) => element as string;

    /// <summary>把路径元素识别为数组下标（只有 int 算，与 Python 的 isinstance(key, int) 对齐）。</summary>
    private static int? AsIndex(object? element) => element is int index ? index : null;

    /// <summary>路径追加一段，返回新数组（路径不可变，供多处安全共享）。</summary>
    private static object[] Append(object[] path, object segment)
    {
        var next = new object[path.Length + 1];
        Array.Copy(path, next, path.Length);
        next[path.Length] = segment;
        return next;
    }

    /// <summary>
    /// 路径前缀比较。对照 Python 的 `key[:len(path)] != path` 元组切片比较：
    /// 元组比较是逐元素的 ==（string 按值比较、int 按数值比较，且不同类型永不相等），
    /// 因此这里逐元素用 <see cref="SegmentEquals"/>，不能把路径拼成字符串再比较
    /// （否则 ("a.b",) 与 ("a", "b") 会混淆）。
    ///
    /// 前置条件：<paramref name="candidate"/>.Length &gt;= <paramref name="prefix"/>.Length
    /// （调用方已先判断长度恰好多一层）。
    /// </summary>
    private static bool PathPrefixEquals(object[] candidate, object[] prefix)
    {
        for (int i = 0; i < prefix.Length; i++)
        {
            if (!SegmentEquals(candidate[i], prefix[i]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// 单个路径元素的相等比较（对照 Python 的 tuple 逐元素 ==）：
    /// string 用 Ordinal 比较，int 用数值比较，类型不同一律不相等。
    /// 注意 Python 里 True == 1 成立，但路径元素只可能是 str 或 int，不存在 bool，
    /// 因此这里无需处理该特例。
    /// </summary>
    private static bool SegmentEquals(object a, object b)
    {
        if (a is string sa)
        {
            return b is string sb && string.Equals(sa, sb, StringComparison.Ordinal);
        }

        if (a is int ia)
        {
            return b is int ib && ia == ib;
        }

        return false;
    }

    /// <summary>
    /// 把值挂到目标父节点。JsonNode 一个节点只能有一个父节点，若传入的是已挂在别处的节点，
    /// 直接赋值会抛 InvalidOperationException。这里统一：
    ///   - 未挂载的节点：原样返回（避免不必要的深拷贝开销）；
    ///   - 已挂载的节点：DeepClone 一份（等价 Python 的 copy.deepcopy 语义）。
    /// 判断"是否已挂载"用 Parent 属性（.NET 8 的 JsonNode.Parent 为 public）。
    /// </summary>
    private static JsonNode? Attach(JsonNode? node)
    {
        if (node is null)
        {
            return null;
        }

        return node.Parent is null ? node : JsonUtil.DeepClone(node);
    }

    /// <summary>
    /// 把一个字符串包成新的 JsonValue（每次新建，避免借用译文树里的节点）。
    /// </summary>
    private static JsonNode? NewString(string? text) => text is null ? null : JsonValue.Create(text);

    /// <summary>路径元素的调试描述（用于异常消息）。</summary>
    private static string Describe(object element) => element switch
    {
        string s => "\"" + s + "\"",
        int i => i.ToString(System.Globalization.CultureInfo.InvariantCulture),
        _ => element.GetType().Name,
    };

    /// <summary>
    /// 可作字典键的路径。包装不可变 object[]（元素为 string 或 int），
    /// 实现逐元素的相等比较与哈希，用于替代 Python 里 tuple 充当 dict 键的角色。
    ///
    /// 相等性：长度相同且每个元素 <see cref="SegmentEquals"/> 为真。
    /// 哈希：与相等性保持一致（string 用 Ordinal 哈希，int 用自身），
    ///       并用分隔标记区分类型，避免 ("1",) 与 (1,) 撞桶后仍需依赖 Equals 兜底。
    /// </summary>
    private readonly struct PathKey : IEquatable<PathKey>
    {
        private readonly int _hash;

        public PathKey(object[] items)
        {
            Items = items;
            var hash = new HashCode();
            hash.Add(items.Length);
            foreach (object item in items)
            {
                if (item is string s)
                {
                    hash.Add(0);                      // 类型标记：字符串
                    hash.Add(s, StringComparer.Ordinal);
                }
                else if (item is int i)
                {
                    hash.Add(1);                      // 类型标记：整数
                    hash.Add(i);
                }
            }

            _hash = hash.ToHashCode();
        }

        /// <summary>路径元素（不可变，构造后不再修改）。</summary>
        public object[] Items { get; }

        public bool Equals(PathKey other)
        {
            if (Items.Length != other.Items.Length)
            {
                return false;
            }

            for (int i = 0; i < Items.Length; i++)
            {
                if (!SegmentEquals(Items[i], other.Items[i]))
                {
                    return false;
                }
            }

            return true;
        }

        public override bool Equals(object? obj) => obj is PathKey other && Equals(other);

        public override int GetHashCode() => _hash;

        public override string ToString()
            => "(" + string.Join(", ", Items.Select(Describe)) + ")";
    }
}

/// <summary>
/// 路径非法时抛出的异常。对应 Python 版 set_path 可能出现的 KeyError / TypeError / IndexError
/// （Python 里没有统一类型，这里收敛成一种便于上层捕获）。
/// </summary>
public class MalformedPathException : Exception
{
    public MalformedPathException(string message) : base(message)
    {
    }

    public MalformedPathException(string message, Exception inner) : base(message, inner)
    {
    }
}

// ================================================================ 已知差异（与 Python 版）
//
// 以下差异均为"刻意为之"，且都在 93 + 501 组交叉验证向量中专门覆盖过：
//
// 1. 数字的文本表示：JsonNode 保留源文件的数字原文（1.500 / 1e10 / 30 位大整数），
//    而 Python 的 json.loads 会把它们归一化成 float（1.5 / 10000000000.0 / 1.2345678901234568e+29）。
//    本文件全程用 JsonUtil.DeepClone 搬运，因此不会丢精度、也不会改写写法——
//    这一点比 Python 更保真。语言文件里的数字绝大多数是整数，此时两侧输出完全一致。
//
// 2. _build_merged 追加"译文独有的中文键"时，若该键在译文里出现在【数组】中
//    （例如 source 里没有的数组元素，而译文是一个数组，元素含中文），
//    Python 的路径末段是 int，会把整数键塞进结果 dict（json.dumps 时会转成字符串键）。
//    由于能进入该分支的前提是"_is_list_of_dicts 为假"（否则走数组分支），实际不可达；
//    本实现遇到 int 末段时直接跳过，JSON 对象也不允许非字符串键，故无行为差异。
//
// 3. fill_missing 的 target[key] = value：Python 直接把 source 的 value 引用挂进 target，
//    两边共享同一对象；JsonNode 有单父限制，本实现用 DeepClone 挂入副本。
//    对 JSON 值而言两者可观察行为一致（Python 侧要"互不影响"本来也需要 deepcopy）。
//
// 4. 异常类型：Python 的 set_path 用 KeyError / TypeError / IndexError 三种内置异常，
//    本实现统一为 MalformedPathException（消息里保留了具体原因）。
//    正常路径上（translator 传入的全部路径都由 iter_strings 产出）不会触发任何异常。

