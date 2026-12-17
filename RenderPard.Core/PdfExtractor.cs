using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace RenderPard.Core;

// Use the bundled Windows x64 PDFium directly. Its API requires serialized access
// and the input buffer must stay alive until FPDF_CloseDocument.
public static class PdfExtractor
{
    private static readonly object Gate = new();
    private const string Library = @"x64\pdfium.dll";

    [DllImport(Library)] private static extern void FPDF_InitLibrary();
    [DllImport(Library)] private static extern void FPDF_DestroyLibrary();
    [DllImport(Library)] private static extern IntPtr FPDF_LoadMemDocument(IntPtr bytes, int length, IntPtr password);
    [DllImport(Library)] private static extern void FPDF_CloseDocument(IntPtr document);
    [DllImport(Library)] private static extern int FPDF_GetPageCount(IntPtr document);
    [DllImport(Library)] private static extern IntPtr FPDF_LoadPage(IntPtr document, int index);
    [DllImport(Library)] private static extern void FPDF_ClosePage(IntPtr page);
    [DllImport(Library)] private static extern double FPDF_GetPageWidth(IntPtr page);
    [DllImport(Library)] private static extern double FPDF_GetPageHeight(IntPtr page);
    [DllImport(Library)] private static extern IntPtr FPDFBitmap_Create(int width, int height, int alpha);
    [DllImport(Library)] private static extern IntPtr FPDFBitmap_GetBuffer(IntPtr bitmap);
    [DllImport(Library)] private static extern int FPDFBitmap_GetStride(IntPtr bitmap);
    [DllImport(Library)] private static extern void FPDFBitmap_Destroy(IntPtr bitmap);
    [DllImport(Library)] private static extern void FPDFBitmap_FillRect(IntPtr bitmap, int left, int top, int width, int height, uint color);
    [DllImport(Library)] private static extern void FPDF_RenderPageBitmap(IntPtr bitmap, IntPtr page, int left, int top,
        int width, int height, int rotate, int flags);

    public static List<string> ExtractPages(string pdfFilePath)
    {
        lock (Gate)
        {
            var bytes = File.ReadAllBytes(pdfFilePath);
            var results = new List<string>();
            var buffer = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            try
            {
                FPDF_InitLibrary();
                try
                {
                    var doc = FPDF_LoadMemDocument(buffer.AddrOfPinnedObject(), bytes.Length, IntPtr.Zero);
                    if (doc == IntPtr.Zero) throw new InvalidDataException("Не удалось открыть PDF или документ защищён паролем.");
                    try
                    {
                        int count = FPDF_GetPageCount(doc);
                        if (count < 1) throw new InvalidDataException("В документе нет страниц.");
                        for (int i = 0; i < count; i++)
                        {
                            var page = FPDF_LoadPage(doc, i);
                            if (page == IntPtr.Zero) throw new InvalidDataException($"Не удалось прочитать страницу {i + 1}.");
                            try
                            {
                                string path = Path.Combine(Path.GetTempPath(), $"renderpard_{Guid.NewGuid():N}.png");
                                results.Add(path);
                                Render(page, path);
                            }
                            finally { FPDF_ClosePage(page); }
                        }
                    }
                    finally { FPDF_CloseDocument(doc); }
                }
                finally { FPDF_DestroyLibrary(); }
                return results;
            }
            catch
            {
                foreach (string path in results) OutputPaths.TryDelete(path);
                throw;
            }
            finally { buffer.Free(); }
        }
    }

    private static void Render(IntPtr page, string path)
    {
        int width = checked((int)Math.Round(FPDF_GetPageWidth(page) * 300 / 72));
        int height = checked((int)Math.Round(FPDF_GetPageHeight(page) * 300 / 72));
        if (width <= 0 || height <= 0 || (long)width * height > int.MaxValue / 4)
            throw new InvalidDataException("Недопустимый размер страницы PDF.");
        var handle = FPDFBitmap_Create(width, height, 1);
        if (handle == IntPtr.Zero) throw new InvalidOperationException("Не удалось создать изображение PDF.");
        try
        {
            FPDFBitmap_FillRect(handle, 0, 0, width, height, 0xffffffff);
            FPDF_RenderPageBitmap(handle, page, 0, 0, width, height, 0, 1 | 0x800);
            using var bitmap = new Bitmap(width, height, FPDFBitmap_GetStride(handle),
                PixelFormat.Format32bppArgb, FPDFBitmap_GetBuffer(handle));
            bitmap.SetResolution(300, 300);
            bitmap.Save(path, ImageFormat.Png);
        }
        finally { FPDFBitmap_Destroy(handle); }
    }
}
