using System;
using System.Collections.Generic;
using System.Text;

namespace FocusNote.Services.Ink;

/// <summary>
/// 识别输出守恒检查：把“用户实际写的字符”与“模型认出的字符”做 LCS 对比，
/// 明确指出无来源插入和丢失的字符。用于真实误识回归集/未来的自动提交门禁，
/// 不参与当前界面识别。典型失败：期望「1、力学。」→实际「人力学」，
/// 插入「人」，丢失「1、。」；这类输出必须被拒绝，不能自动改写。
/// </summary>
public static class TextConservation
{
    public readonly record struct Result(string Inserted, string Deleted)
    {
        public bool IsExact => Inserted.Length == 0 && Deleted.Length == 0;
    }

    public static Result Diff(string expected, string actual)
    {
        expected ??= "";
        actual ??= "";
        var n = expected.Length;
        var m = actual.Length;
        var lcs = new int[n + 1, m + 1];
        for (var i = n - 1; i >= 0; i--)
        for (var j = m - 1; j >= 0; j--)
            lcs[i, j] = expected[i] == actual[j]
                ? lcs[i + 1, j + 1] + 1
                : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);

        var inserted = new StringBuilder();
        var deleted = new StringBuilder();
        int a = 0, b = 0;
        while (a < n && b < m)
        {
            if (expected[a] == actual[b])
            {
                a++;
                b++;
            }
            else if (lcs[a + 1, b] >= lcs[a, b + 1])
            {
                deleted.Append(expected[a++]);
            }
            else
            {
                inserted.Append(actual[b++]);
            }
        }
        while (a < n) deleted.Append(expected[a++]);
        while (b < m) inserted.Append(actual[b++]);
        return new Result(inserted.ToString(), deleted.ToString());
    }
}
