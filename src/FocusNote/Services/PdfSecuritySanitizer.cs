using System.Runtime.InteropServices;

namespace FocusNote.Services;

/// <summary>
/// 把「只设所有者密码、用户密码为空」的 PDF 洗成无加密标准 PDF。
///
/// <para>
/// 这类水印版试卷在阅读器里双击就能看（空用户密码合法），但导出走的是 PDFsharp 1.50，
/// 它对这种加密支持有缺陷：流没被解密就被当 FlateDecode 解压，SharpZipLib 抛
/// "Header checksum illegal"。所以凡是 PDFsharp 要吃的源文件，先进这里过一道。
/// </para>
///
/// <para>
/// 用现成的 pdfium_tile.dll 的 <c>FPDF_SaveAsCopy</c> + <c>FPDF_REMOVE_SECURITY</c>：
/// 按矢量重写整份文档，文字仍可选中，体积也基本不变；不需要新依赖。
/// PDFium 不是线程安全的，所有调用都和 <see cref="PdfTileRenderer"/> 共用同一把锁。
/// </para>
/// </summary>
public static class PdfSecuritySanitizer
{
    // fpdf_save.h: FPDF_REMOVE_SECURITY = 3（注意不是 1|2 的位组合，而就是一个独立取值）
    private const uint FpdfRemoveSecurity = 3;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int WriteBlockDelegate(IntPtr fileWrite, IntPtr data, uint size);

    [StructLayout(LayoutKind.Sequential)]
    private struct FpdfFileWrite
    {
        public int Version;

        [MarshalAs(UnmanagedType.FunctionPtr)]
        public WriteBlockDelegate WriteBlock;
    }

    [DllImport("pdfium_tile", CallingConvention = CallingConvention.StdCall)]
    private static extern void FPDF_InitLibrary();

    [DllImport("pdfium_tile", CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Ansi)]
    private static extern IntPtr FPDF_LoadDocument(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? password);

    /// <summary>-1 = 没有安全处理器；0~5 = 加密修订号。</summary>
    [DllImport("pdfium_tile", CallingConvention = CallingConvention.StdCall)]
    private static extern int FPDF_GetSecurityHandlerRevision(IntPtr document);

    [DllImport("pdfium_tile", CallingConvention = CallingConvention.StdCall)]
    private static extern int FPDF_SaveAsCopy(IntPtr document, ref FpdfFileWrite fileWrite, uint flags);

    [DllImport("pdfium_tile", CallingConvention = CallingConvention.StdCall)]
    private static extern void FPDF_CloseDocument(IntPtr document);

    /// <summary>
    /// 这份 PDF 是否带 PDFium 认得出的加密。打不开的文件返回 false，
    /// 让正常的导入/报错流程去处理，别在这儿挡道。
    /// </summary>
    public static bool IsEncrypted(string path)
    {
        if (!File.Exists(path)) return false;

        lock (PdfTileRenderer.Gate)
        {
            FPDF_InitLibrary();
            var doc = FPDF_LoadDocument(path, null);
            if (doc == IntPtr.Zero) return false;

            try
            {
                return FPDF_GetSecurityHandlerRevision(doc) >= 0;
            }
            finally
            {
                FPDF_CloseDocument(doc);
            }
        }
    }

    /// <summary>
    /// 导入用：把外部 PDF 复制到库内。加密的话先洗成无加密副本再落盘，
    /// 这样以后显示、批注、导出、备份全都拿到干净文件。
    /// 洗不出来就原样复制（老行为），别因为工具问题让用户导入不了。
    /// </summary>
    public static void CopySanitized(string sourcePath, string targetPath)
    {
        var dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        string? tmp = null;
        try
        {
            if (!IsEncrypted(sourcePath))
            {
                File.Copy(sourcePath, targetPath, overwrite: true);
                return;
            }

            tmp = targetPath + ".clean.tmp";
            InkProbe.Log($"PDF-CLEAN import start {Path.GetFileName(sourcePath)}");

            if (!TrySaveWithoutSecurity(sourcePath, tmp))
            {
                InkProbe.Log("PDF-CLEAN import fail 回退原样复制");
                File.Copy(sourcePath, targetPath, overwrite: true);
                return;
            }

            File.Move(tmp, targetPath, overwrite: true);
            InkProbe.Log($"PDF-CLEAN import done {Path.GetFileName(targetPath)}");
        }
        finally
        {
            DeleteTemp(tmp);
        }
    }

    /// <summary>
    /// 导出用：库里可能还有老版本留下来的加密 PDF。给它做一份临时干净副本，
    /// 给 PDFsharp 的 XPdfForm 吃；返回 null 表示不用洗（或洗失败，继续用原件）。
    /// 调用方负责在导出结束后 <see cref="DeleteTemp"/>。
    /// </summary>
    public static string? PrepareForPdfSharp(string sourcePath)
    {
        if (!IsEncrypted(sourcePath)) return null;

        var tmp = Path.Combine(Path.GetTempPath(), $"focusnote-clean-{Guid.NewGuid():N}.pdf");
        InkProbe.Log($"PDF-CLEAN export start {Path.GetFileName(sourcePath)}");

        if (!TrySaveWithoutSecurity(sourcePath, tmp))
        {
            InkProbe.Log("PDF-CLEAN export fail 回退原件");
            DeleteTemp(tmp);
            return null;
        }

        InkProbe.Log($"PDF-CLEAN export done {tmp}");
        return tmp;
    }

    /// <summary>删临时文件，失败就当没看见。</summary>
    public static void DeleteTemp(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // 临时文件清不掉不影响功能
        }
    }

    /// <summary>真的调用 PDFium 去掉安全字典；成功才留下输出文件。</summary>
    private static bool TrySaveWithoutSecurity(string sourcePath, string targetPath)
    {
        lock (PdfTileRenderer.Gate)
        {
            FPDF_InitLibrary();

            var doc = FPDF_LoadDocument(sourcePath, null);
            if (doc == IntPtr.Zero)
            {
                InkProbe.Log("PDF-CLEAN load fail");
                return false;
            }

            try
            {
                long written;
                bool saveOk;

                using (var stream = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    WriteBlockDelegate callback = (_, data, size) =>
                    {
                        if (data == IntPtr.Zero || size == 0) return 1;
                        var bytes = new byte[(int)size];
                        Marshal.Copy(data, bytes, 0, (int)size);
                        stream.Write(bytes, 0, (int)size);
                        return 1;
                    };

                    var fileWrite = new FpdfFileWrite
                    {
                        Version = 1,
                        WriteBlock = callback
                    };

                    saveOk = FPDF_SaveAsCopy(doc, ref fileWrite, FpdfRemoveSecurity) != 0;
                    stream.Flush();
                    written = stream.Length;

                    // 委托要活到 P/Invoke 返回之后
                    GC.KeepAlive(callback);
                }

                if (!saveOk || written == 0) return false;

                // 再打开一次确认安全处理器真的没了（只看 save 返回值不够）
                var verify = FPDF_LoadDocument(targetPath, null);
                if (verify == IntPtr.Zero) return false;

                try
                {
                    return FPDF_GetSecurityHandlerRevision(verify) < 0;
                }
                finally
                {
                    FPDF_CloseDocument(verify);
                }
            }
            catch (Exception ex)
            {
                InkProbe.Log($"PDF-CLEAN exception {ex.GetType().Name} {ex.Message}");
                return false;
            }
            finally
            {
                FPDF_CloseDocument(doc);
            }
        }
    }
}
