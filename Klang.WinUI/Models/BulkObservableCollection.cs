using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace Klang_WinUI.Models;

/// <summary>
/// 可以整体替换内容的 ObservableCollection：<see cref="ReplaceAll"/> 只发一次 Reset 通知。
/// 普通的 Clear + 逐个 Add 会给列表控件发几万次通知，曲库上万首时每刷新一次要多花几十毫秒。
/// 其余用法（拖动排序时的删除 / 插入）和普通 ObservableCollection 一样。
/// </summary>
public sealed class BulkObservableCollection<T> : ObservableCollection<T>
{
    public void ReplaceAll(IEnumerable<T> items)
    {
        CheckReentrancy();
        Items.Clear();
        foreach (var item in items) Items.Add(item);
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
