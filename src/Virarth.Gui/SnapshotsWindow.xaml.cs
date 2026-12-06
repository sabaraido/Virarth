using System.Windows;
using System.Windows.Controls;

namespace Virarth.Gui;

public partial class SnapshotsWindow : Window
{
    readonly string _name;

    public SnapshotsWindow(string name)
    {
        InitializeComponent();
        _name = name;
        TitleText.Text = $"{name} のスナップショット";
        TagBox.Text = DateTime.Now.ToString("yyyyMMdd-HHmm");
        Refresh();
    }

    Snapshot? Selected => List.SelectedItem as Snapshot;

    void Refresh()
    {
        List.ItemsSource = VmOps.Snapshots(_name).OrderByDescending(s => s.Date).ToList();
        List_SelectionChanged(this, null!);
    }

    void List_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        LoadButton.IsEnabled = DeleteButton.IsEnabled = Selected is not null;

    void Save_Click(object sender, RoutedEventArgs e)
    {
        VmOps.SaveSnapshot(_name, TagBox.Text.Trim());
        Refresh();
    }

    void Load_Click(object sender, RoutedEventArgs e)
    {
        var s = Selected!;
        if (MessageBox.Show(this, $"ディスクを「{s.Tag}」（{s.Date:yyyy/MM/dd HH:mm}）の状態に戻しますか？\nそれ以降の変更は失われます。",
                "スナップショット", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        VmOps.LoadSnapshot(_name, s.Tag);
        MessageBox.Show(this, $"「{s.Tag}」の状態に戻しました。", "スナップショット");
    }

    void Delete_Click(object sender, RoutedEventArgs e)
    {
        var s = Selected!;
        if (MessageBox.Show(this, $"スナップショット「{s.Tag}」を削除しますか？", "スナップショット",
                MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        VmOps.DeleteSnapshot(_name, s.Tag);
        Refresh();
    }
}
