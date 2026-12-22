using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Windows.Foundation;
using Windows.UI.Input.Inking;

namespace FocusNote.Services;

public static class CharRecognizer
{
	public const double MinAutoConfidence = 0.6;

	public static IReadOnlyList<string> RecognizeChar(IReadOnlyList<InkStroke> strokes, bool digitHint = false)
	{
		IReadOnlyList<(string, double)> readOnlyList = RecognizeScored(strokes, digitHint);
		if (readOnlyList.Count == 0)
		{
			return Array.Empty<string>();
		}
		List<string> list = new List<string>(readOnlyList.Count);
		foreach (var item in readOnlyList)
		{
			list.Add(item.Item1);
		}
		return list;
	}

	public static IReadOnlyList<(string Char, double Prob)> RecognizeScored(IReadOnlyList<InkStroke> strokes, bool digitHint = false)
	{
		if (strokes.Count == 0)
		{
			return Array.Empty<(string, double)>();
		}
		string personal = PersonalGlyphs.TryMatch(strokes);
		if (!AppSettings.OchwHwrEnabled)
		{
			if (personal != null)
			{
				return new[] { (personal, 1.0) };
			}
			return Array.Empty<(string, double)>();
		}
		Stopwatch stopwatch = Stopwatch.StartNew();
		bool digitHint2 = digitHint;
		IReadOnlyList<(string, double)> readOnlyList = StrokeRecognizer.Recognize(strokes, 8, null, keepOrder: false, digitHint2);
		stopwatch.Stop();
		if (readOnlyList.Count == 0)
		{
			InkProbe.Log($"RECO char empty strokes={strokes.Count} {stopwatch.ElapsedMilliseconds}ms" + (StrokeRecognizer.Available ? "" : " (model not available)"));
			if (personal != null)
			{
				return new[] { (personal, 1.0) };
			}
			return Array.Empty<(string, double)>();
		}
		List<(string, double)> list = new List<(string, double)>(readOnlyList.Count + 1);
		foreach (var item in readOnlyList)
		{
			string text = item.Item1.Trim();
			if (!string.IsNullOrWhiteSpace(text))
			{
				list.Add((text, item.Item2));
			}
		}
		if (personal != null)
		{
			list.RemoveAll(((string Char, double Prob) c) => c.Char == personal);
			list.Insert(0, (personal, 1.0));
		}
		InkProbe.Log($"RECO char {stopwatch.ElapsedMilliseconds}ms strokes={strokes.Count} cands=[{string.Join(",", from c in list.Take(6)
			select c.Item1)}]");
		return list;
	}

	public static async Task<IReadOnlyList<string>> RecognizeCharAsync(IReadOnlyList<InkStroke> strokes, bool digitHint = false)
	{
		IReadOnlyList<(string, double)> scored = await RecognizeScoredAsync(strokes, digitHint);
		if (scored.Count == 0) return Array.Empty<string>();
		List<string> list = new List<string>(scored.Count);
		foreach (var item in scored) list.Add(item.Item1);
		return list;
	}

	/// <summary>
	/// 异步版本：InkStroke 在调用线程（UI）上处理，ONNX 推理由 StrokeRecognizer 放到线程池。
	/// 美化流程里的逐字候选走这里，避免把 UI 线程卡在推理上。
	/// </summary>
	public static async Task<IReadOnlyList<(string Char, double Prob)>> RecognizeScoredAsync(IReadOnlyList<InkStroke> strokes, bool digitHint = false)
	{
		if (strokes.Count == 0) return Array.Empty<(string, double)>();

		string personal = PersonalGlyphs.TryMatch(strokes);
		if (!AppSettings.OchwHwrEnabled)
		{
			if (personal != null) return new[] { (personal, 1.0) };
			return Array.Empty<(string, double)>();
		}

		Stopwatch stopwatch = Stopwatch.StartNew();
		IReadOnlyList<(string, double)> recognized =
			await StrokeRecognizer.RecognizeAsync(strokes, 8, null, keepOrder: false, digitHint: digitHint);
		stopwatch.Stop();

		if (recognized.Count == 0)
		{
			InkProbe.Log($"RECO char empty strokes={strokes.Count} {stopwatch.ElapsedMilliseconds}ms" + (StrokeRecognizer.Available ? "" : " (model not available)"));
			if (personal != null) return new[] { (personal, 1.0) };
			return Array.Empty<(string, double)>();
		}

		List<(string, double)> list = new List<(string, double)>(recognized.Count + 1);
		foreach (var item in recognized)
		{
			string text = item.Item1.Trim();
			if (!string.IsNullOrWhiteSpace(text)) list.Add((text, item.Item2));
		}
		if (personal != null)
		{
			list.RemoveAll(c => c.Item1 == personal);
			list.Insert(0, (personal, 1.0));
		}
		InkProbe.Log($"RECO char {stopwatch.ElapsedMilliseconds}ms strokes={strokes.Count} cands=[{string.Join(",", list.Take(6).Select(c => c.Item1))}]");
		return list;
	}

	public static bool IsCircledNumber(char ch)
	{
		if (ch >= '①')
		{
			return ch <= '⑩';
		}
		return false;
	}

	/// <summary>
	/// 能作为「一个字」落成印刷体的字符：汉字、阿拉伯数字、圈码、拉丁字母。
	/// <para>0.9.128 起字母也算。之前这里只认汉字/数字/圈码，于是候选里明明有
	/// 字母也会被跳过，顺位取到后面的数字 —— 写 o 得 0、写 l 得 1 的另一半原因。</para>
	/// </summary>
	public static bool IsUsableChar(char ch)
	{
		if (ch >= '一' && ch <= '鿿')
		{
			return true;
		}
		if (ch >= '0' && ch <= '9')
		{
			return true;
		}
		if (ch >= '①' && ch <= '⑩')
		{
			return true;
		}
		return IsLatinLetter(ch);
	}

	/// <summary>拉丁字母（含大小写）。字母和数字的笔形重叠最多，凡是「候选里有字母
	/// 就别硬当数字」的判定都走这里。</summary>
	public static bool IsLatinLetter(char ch)
	{
		return ch is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z');
	}

	public static string? PreferText(IReadOnlyList<InkStroke> strokes, Func<char, bool> reject, bool allowRing = false)
	{
		IReadOnlyList<string> readOnlyList = RecognizeChar(strokes);
		// 只看前 3 位：再往后就是「丿」「刀」这类低分误候选，多看只会把噪声当字。
		for (int i = 0; i < readOnlyList.Count && i < 3; i++)
		{
			string text = readOnlyList[i];
			if (text.Length == 1)
			{
				char c = text[0];
				if (IsUsableChar(c) && (allowRing || !IsCircledNumber(c)) && !reject(c))
				{
					return text;
				}
			}
		}
		return null;
	}

	public static string? PickFrom(IReadOnlyList<string> cands, Func<char, bool> reject, char? agreeWith, bool allowRing = false)
	{
		if (agreeWith.HasValue)
		{
			char valueOrDefault = agreeWith.GetValueOrDefault();
			for (int i = 0; i < cands.Count && i < 5; i++)
			{
				if (SameAs(cands[i], valueOrDefault))
				{
					return cands[i];
				}
			}
		}
		for (int j = 0; j < cands.Count && j < 3; j++)
		{
			string text = cands[j];
			if (text.Length == 1)
			{
				char c = text[0];
				if (IsUsableChar(c) && (allowRing || !IsCircledNumber(c)) && !reject(c))
				{
					return text;
				}
			}
		}
		return null;
	}

	public static double ProbOf(IReadOnlyList<(string Char, double Prob)> scored, string? picked)
	{
		if (picked == null)
		{
			return 0.0;
		}
		foreach (var (text, result) in scored)
		{
			if (text == picked)
			{
				return result;
			}
		}
		return 0.0;
	}

	public static bool SameAs(string? cand, char want)
	{
		if (cand == null || cand.Length != 1)
		{
			return false;
		}
		char c = cand[0];
		if (c == want)
		{
			return true;
		}
		if (char.IsDigit(c) && char.IsDigit(want))
		{
			return (int)char.GetNumericValue(c) == (int)char.GetNumericValue(want);
		}
		return false;
	}

	public static void SelfTest()
	{
		InkProbe.Log($"RECO-SELF engine=ochwpro available={StrokeRecognizer.Available} per={8}+{10}");
		Try("一", new(int, int)[1][] { new(int, int)[4]
		{
			(30, 80),
			(55, 80),
			(80, 80),
			(105, 80)
		} });
		Try("1", new(int, int)[1][] { new(int, int)[4]
		{
			(70, 30),
			(70, 55),
			(70, 80),
			(70, 105)
		} }, null, digit: true);
		// 0.9.128：字母回归。这四笔的形状和任何数字都不像，只可能被两条旧路坑到：
		// ① 数字优先把数字顶到候选最前；② IsUsableChar 不认字母 → 跳过字母取数字。
		// 现在它们应该原样出字母，日志里 pick 是字母才算过。
		Try("v", new(int, int)[1][] { new(int, int)[5]
		{
			(25, 30),
			(45, 70),
			(58, 100),
			(72, 70),
			(92, 30)
		} });
		Try("L", new(int, int)[2][]
		{
			new(int, int)[4]
			{
				(35, 25),
				(35, 50),
				(35, 80),
				(35, 105)
			},
			new(int, int)[4]
			{
				(35, 105),
				(55, 105),
				(80, 105),
				(98, 105)
			}
		});
		Try("c", new(int, int)[1][] { new(int, int)[7]
		{
			(95, 40),
			(70, 25),
			(45, 30),
			(32, 55),
			(35, 85),
			(55, 105),
			(90, 108)
		} });
		Try("s", new(int, int)[1][] { new(int, int)[8]
		{
			(95, 30),
			(62, 22),
			(38, 38),
			(58, 58),
			(88, 70),
			(92, 92),
			(62, 108),
			(30, 98)
		} });
		Try("2", new(int, int)[1][] { new(int, int)[7]
		{
			(35, 50),
			(50, 35),
			(75, 35),
			(95, 50),
			(80, 70),
			(45, 100),
			(105, 100)
		} }, null, digit: true);
		Try("0", new(int, int)[1][] { new(int, int)[9]
		{
			(80, 25),
			(110, 40),
			(120, 70),
			(110, 100),
			(80, 115),
			(50, 100),
			(40, 70),
			(50, 40),
			(80, 25)
		} }, null, digit: true);
		Try("5", new(int, int)[1][] { new(int, int)[8]
		{
			(105, 25),
			(55, 25),
			(50, 55),
			(80, 60),
			(105, 75),
			(100, 105),
			(70, 115),
			(45, 100)
		} }, null, digit: true);
		Try("6", new(int, int)[1][] { new(int, int)[10]
		{
			(105, 25),
			(75, 40),
			(55, 70),
			(55, 100),
			(75, 115),
			(100, 110),
			(110, 85),
			(95, 70),
			(70, 72),
			(55, 85)
		} }, null, digit: true);
		Try("①", new(int, int)[2][]
		{
			new(int, int)[9]
			{
				(80, 20),
				(112, 40),
				(120, 70),
				(112, 100),
				(80, 120),
				(48, 100),
				(40, 70),
				(48, 40),
				(80, 20)
			},
			new(int, int)[4]
			{
				(80, 50),
				(78, 65),
				(76, 80),
				(74, 95)
			}
		}, 20);
		Try("十", new(int, int)[2][]
		{
			new(int, int)[4]
			{
				(30, 68),
				(55, 68),
				(80, 68),
				(105, 68)
			},
			new(int, int)[4]
			{
				(68, 30),
				(68, 55),
				(68, 80),
				(68, 110)
			}
		});
		Try("王", new(int, int)[4][]
		{
			new(int, int)[3]
			{
				(10, 15),
				(90, 15),
				(170, 15)
			},
			new(int, int)[3]
			{
				(10, 50),
				(90, 50),
				(170, 50)
			},
			new(int, int)[3]
			{
				(10, 85),
				(90, 85),
				(170, 85)
			},
			new(int, int)[3]
			{
				(85, 15),
				(85, 50),
				(85, 85)
			}
		});
		(int, int)[] array = new(int, int)[16];
		for (int i = 0; i < 16; i++)
		{
			double num = (double)i * Math.PI * 2.0 / 16.0;
			array[i] = ((int)(70.0 + 52.0 * Math.Cos(num)), (int)(62.0 + 52.0 * Math.Sin(num)));
		}
		Try("①", new(int, int)[2][]
		{
			array,
			new(int, int)[2]
			{
				(66, 55),
				(66, 95)
			}
		}, 20);
		Try("②", new(int, int)[2][]
		{
			array,
			new(int, int)[6]
			{
				(52, 45),
				(68, 36),
				(86, 45),
				(72, 68),
				(50, 92),
				(90, 92)
			}
		}, 20);
	}

	private static void Try(string label, (int X, int Y)[][] strokes, int? per = null, bool digit = false)
	{
		List<InkStroke> list = new List<InkStroke>();
		foreach ((int X, int Y)[] obj in strokes)
		{
			List<InkPoint> list2 = new List<InkPoint>();
			(int, int)[] array = obj;
			for (int j = 0; j < array.Length; j++)
			{
				(int, int) tuple = array[j];
				list2.Add(new InkPoint(new Point(tuple.Item1, tuple.Item2), 0.5f));
			}
			try
			{
				InkStrokeBuilder inkStrokeBuilder = new InkStrokeBuilder();
				list.Add(inkStrokeBuilder.CreateStrokeFromInkPoints(list2, Matrix3x2.Identity));
			}
			catch (Exception ex)
			{
				InkProbe.Log("RECO-SELF build " + label + " fail " + ex.Message);
				return;
			}
		}
		IReadOnlyList<string> readOnlyList = RecognizeChar(list, digit);
		if (per.HasValue)
		{
			int valueOrDefault = per.GetValueOrDefault();
			IReadOnlyList<(string, double)> readOnlyList2 = StrokeRecognizer.Recognize(list, 8, valueOrDefault);
			if (readOnlyList2.Count > 0)
			{
				readOnlyList = readOnlyList2.Select<(string, double), string>(((string Char, double Prob) c) => c.Char).ToList();
			}
		}
		string text = ((!per.HasValue) ? PreferText(list, (char _) => false) : PickFrom(readOnlyList, (char _) => false, null));
		string text2 = PickFrom(readOnlyList, (char _) => false, null);
		InkProbe.Log($"RECO-SELF '{label}' -> [{string.Join(",", readOnlyList.Take(6))}] prefer={text ?? "null"} pick={text2 ?? "null"}");
	}
}
