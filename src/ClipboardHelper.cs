using System.Runtime.InteropServices;
using System;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;

namespace PaperTodo;

public static class ClipboardHelper
{
    public static void SetImage(BitmapSource bitmap)
    {
        var dataObject = new DataObject();
        AddImageFormats(dataObject, bitmap);
        try { RetryBusy(() => { Clipboard.SetDataObject(dataObject, copy: true); return true; }); }
        catch (ExternalException ex) when (IsBusy(ex)) { /* best-effort copy */ }
    }

    internal static void AddImageFormats(DataObject data, BitmapSource bitmap)
    {
        var pngStream = new MemoryStream();
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        encoder.Save(pngStream);
        pngStream.Position = 0;

        // The DataObject owns this managed stream until clipboard consumers finish.
        // Keep PNG alpha intact while offering Bitmap to older consumers.
        data.SetData("PNG", pngStream, autoConvert: false);
        data.SetImage(bitmap);
    }

    private static bool IsBusy(ExternalException ex) => ex.HResult == unchecked((int)0x800401D0);

    private static T RetryBusy<T>(Func<T> action)
    {
        for (int attempt = 1; ; attempt++)
        {
            try { return action(); }
            catch (ExternalException ex) when (attempt < 5 && IsBusy(ex)) { Thread.Sleep(15); }
        }
    }

    public static bool TrySetText(string text)
    {
        try { return RetryBusy(() => { Clipboard.SetText(text ?? ""); return true; }); }
        catch { return false; }
    }

    public static bool TryGetText(out string? text)
    {
        text = null;
        try
        {
            text = RetryBusy(() => Clipboard.GetDataObject()?.GetData(DataFormats.UnicodeText) as string);
            return text != null;
        }
        catch { return false; }
    }
}
