using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json;

namespace BiliDesk.Models;

// 视频卡片右键菜单的追加条目定义

/// <summary>
/// 供页面往「视频卡片」右键菜单里追加的条目定义。
///
/// 为什么不用现成的 MenuItem:
/// 直接把 MenuItem 实例放进集合再让 DataTemplate 去渲染, 会丢失"命令参数应该是当前卡片的数据"
/// 这一层语义(MenuItem 自己的 DataContext 是它自身)。用一个纯数据的中转类型,
/// 模板里就能明确地把卡片的 DataContext 作为 CommandParameter 注入。
/// </summary>
public class CardMenuItem
{
    public string Header { get; set; } = "";
    public System.Windows.Input.ICommand? Command { get; set; }

    /// <summary>
    /// 菜单项左侧的图标字形(Segoe Fluent Icons 码位, 形如 "\uE896")。
    /// 留空则图标列收成 0 宽, 不会留下空档。
    /// </summary>
    public string Glyph { get; set; } = "";
}

