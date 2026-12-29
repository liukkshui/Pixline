using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using Sillshot.Services;

namespace Sillshot.UI;

internal static class AssetViewer
{
    internal static bool Copy(BitmapSource? image,string? text) => image is null
        ? ClipboardService.TrySetText(text ?? "",out _) : ClipboardService.TrySetImage(image);

    internal static void Write(string filename,BitmapSource? image,string? text,bool overwrite)
    {
        var tmp=filename+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            if(image is null) File.WriteAllText(tmp,text ?? "");
            else
            {
                var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(image));
                using var stream=new FileStream(tmp,FileMode.CreateNew,FileAccess.Write);encoder.Save(stream);
            }
            File.Move(tmp,filename,overwrite);
        }
        finally { if(File.Exists(tmp))File.Delete(tmp); }
    }
    internal static bool Save(Window owner,BitmapSource? image,string? text,string filename)
    {
        var dialog=new SaveFileDialog { FileName=filename, Filter=image is null ? "UTF-8 文本|*.txt" : "PNG 图片|*.png",OverwritePrompt=true };
        if(dialog.ShowDialog(owner)!=true)return false;
        try { Write(dialog.FileName,image,text,true);return true; }
        catch(Exception ex) { MessageBox.Show(owner,ex.Message,"保存失败");return false; }
    }
    internal static async void Open(
        Sillshot.Core.Storage.ImageAssetHandle? asset,
        string? text,
        Sillshot.Core.Storage.ImageAssetHandle? originalAsset = null,
        Window? owner = null)
    {
        var leases = new List<IDisposable>();
        if (asset is not null) leases.Add(asset.AcquireUsageLock());
        if (originalAsset is not null) leases.Add(originalAsset.AcquireUsageLock());
        try
        {
            var image = asset == null ? null : await asset.GetFullImageAsync();
            var original = originalAsset == null ? null : await originalAsset.GetFullImageAsync();
            if (asset != null && image == null) throw new System.IO.IOException("原图无法读取");
            OpenCore(image, text, original, owner, leases);
        }
        catch (Exception ex)
        {
            foreach (var lease in leases) lease.Dispose();
            System.Windows.MessageBox.Show(ex.Message, "无法打开预览");
        }
    }

    internal static void Open(BitmapSource? image,string? text,BitmapSource? original=null,Window? owner=null) =>
        OpenCore(image, text, original, owner, null);

    private static void OpenCore(
        BitmapSource? image,
        string? text,
        BitmapSource? original,
        Window? owner,
        List<IDisposable>? leases)
    {
        var (workPx, scale) = ScreenWorkArea.GetPhysicalWorkArea(owner);
        var bounds = Sillshot.Core.WindowSizing.ComputeAssetViewer(
            0, 0, workPx.Width / scale, workPx.Height / scale,
            image?.PixelWidth, image?.PixelHeight);
        var placement = Sillshot.Core.WindowSizing.ToPhysicalCentered(workPx, scale, bounds);
        var w=new Window { Title=image is null ? "文字便笺" : "图片预览",Owner=owner };
        ScreenWorkArea.AttachPhysicalPlacement(w, placement);
        w.SetResourceReference(Window.BackgroundProperty,"SurfacePageBrush");
        var panel=new DockPanel{Margin=new Thickness(16)};w.Content=panel;
        var row=new WrapPanel{Margin=new Thickness(0,0,0,12)};DockPanel.SetDock(row,Dock.Top);panel.Children.Add(row);
        var info=new TextBlock { Margin=new Thickness(4,10,4,0),TextWrapping=TextWrapping.Wrap };DockPanel.SetDock(info,Dock.Bottom);panel.Children.Add(info);
        Button Add(string title,Action action)
        {
            var b=new Button{Content=title,Margin=new Thickness(0,2,6,2),Padding=new Thickness(10,0,10,0)};
            b.SetResourceReference(FrameworkElement.StyleProperty,"AppleSecondaryButton");b.Click+=(_,_)=>action();row.Children.Add(b);return b;
        }
        BitmapSource? current=image;
        Image? previewImage = null;
        var box=new TextBox{Text=text??"",AcceptsReturn=true,AcceptsTab=true,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,TextWrapping=TextWrapping.Wrap,FontFamily=new FontFamily("Microsoft YaHei UI, Segoe UI"),Language=System.Windows.Markup.XmlLanguage.GetLanguage("zh-CN"),FontSize=15,Padding=new Thickness(12),BorderThickness=new Thickness(0),IsReadOnly=true};
        Add("复制",()=>info.Text=Copy(current,box.SelectedText.Length>0?box.SelectedText:box.Text)?"已复制到剪贴板":"剪贴板暂不可用");
        Add("另存为",()=>{if(Save(w,current,box.Text,$"窗拍-{DateTime.Now:yyyyMMdd-HHmmss}.{(image is null?"txt":"png")}"))info.Text="已保存";});
        Button? pin=null;pin=Add("置顶",()=>{w.Topmost=!w.Topmost;pin!.Content=w.Topmost?"取消置顶":"置顶";});
        if(image is null)
        {
            var initial=box.FontFamily;
            Add("等宽",()=>box.FontFamily=box.FontFamily==initial?new FontFamily("Consolas, Microsoft YaHei UI"):initial);
            Add("编辑副本",()=>{box.IsReadOnly=false;box.Focus();info.Text="仅编辑副本 · 请另存为或复制，不影响原便笺";});
            var search=new TextBox{Width=110,ToolTip="查找 · Ctrl+F",Margin=new Thickness(0,2,5,2)};search.SetResourceReference(FrameworkElement.StyleProperty,"AppleTextField");row.Children.Add(search);
            void Find()
            {
                if(search.Text.Length==0)return;
                int index=box.Text.IndexOf(search.Text,box.SelectionStart+box.SelectionLength,StringComparison.OrdinalIgnoreCase);
                if(index<0)index=box.Text.IndexOf(search.Text,StringComparison.OrdinalIgnoreCase);
                if(index<0){info.Text="没有找到匹配的文字";return;}
                box.Focus();box.Select(index,search.Text.Length);box.ScrollToLine(box.GetLineIndexFromCharacterIndex(index));info.Text="已定位匹配文字 · F3 继续";
            }
            Add("查找",Find);search.KeyDown+=(_,e)=>{if(e.Key==Key.Enter){Find();e.Handled=true;}};
            w.PreviewKeyDown+=(_,e)=>{ if(e.Key==Key.F && Keyboard.Modifiers==ModifierKeys.Control){search.Focus();search.SelectAll();e.Handled=true;}else if(e.Key==Key.F3){Find();e.Handled=true;} };
            panel.Children.Add(box);info.Text=$"{box.Text.Length} 字 · 可选中部分文字复制 · Ctrl+F 查找";
            w.Closing+=(_,e)=>{if(box.Text!=text && MessageBox.Show(w,"关闭编辑副本？未另存的修改将丢失。","文字便笺",MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes)e.Cancel=true;};
        }
        else
        {
            var view=new Image{Source=image,Stretch=Stretch.Uniform};
            previewImage = view;
            var scroll=new ScrollViewer{Content=view,VerticalScrollBarVisibility=ScrollBarVisibility.Disabled,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled};panel.Children.Add(scroll);
            void Zoom(bool full){scroll.HorizontalScrollBarVisibility=scroll.VerticalScrollBarVisibility=full?ScrollBarVisibility.Auto:ScrollBarVisibility.Disabled;view.Stretch=full?Stretch.None:Stretch.Uniform;}
            Add("适应窗口",()=>Zoom(false)); Add("原始大小",()=>Zoom(true));
            info.Text=$"{image.PixelWidth} × {image.PixelHeight} px";
            if(original!=null) { Button? compare=null;compare=Add("查看原图",()=>{current=ReferenceEquals(current,image)?original:image;view.Source=current;compare!.Content=ReferenceEquals(current,image)?"查看原图":"查看成品";info.Text=ReferenceEquals(current,image)?"当前：编辑成品":"当前：原图 · 复制和保存将使用原图";}); }
        }
        w.Closed += (_, _) =>
        {
            if (previewImage is not null) previewImage.Source = null;
            current = null;
            if (leases is not null)
            {
                foreach (var lease in leases) lease.Dispose();
                leases.Clear();
            }
        };
        w.PreviewKeyDown+=(_,e)=>{if(e.Key==Key.Escape){e.Handled=true;w.Close();}};w.Show();
    }
}
