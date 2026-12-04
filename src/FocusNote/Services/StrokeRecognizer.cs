using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Windows.UI.Input.Inking;

namespace FocusNote.Services;

public static class StrokeRecognizer
{
	public static void SelfTest() { }
	public const int SeqLen = 200;

	public const int PerA = 8;

	public const int PerB = 10;

	public const int PerRing = 20;

	private const double HanziGate = 0.9;

	private const double LatinDigitRatio = 0.6;

	private static InferenceSession? _session;

	private static string[] _chars = Array.Empty<string>();

	private static bool[] _isHan = Array.Empty<bool>();

	private static bool[] _isDigit = Array.Empty<bool>();

	private static bool[] _isLatin = Array.Empty<bool>();

	private static bool _probed;

	private static bool _available;

	public static int PerStrokePoints { get; set; } = 8;

	public static bool Available
	{
		get
		{
			Ensure();
			return _available;
		}
	}

	private static void Ensure()
	{
		if (_probed)
		{
			return;
		}
		_probed = true;
		try
		{
			string text = Path.Combine(AppContext.BaseDirectory, "Assets", "HWR");
			string text2 = Path.Combine(text, "ochwpro-harmony.onnx");
			string path = Path.Combine(text, "char_index.json");
			if (!File.Exists(text2) || !File.Exists(path))
			{
				InkProbe.Log("OCHW missing assets dir=" + text);
				return;
			}
			using JsonDocument jsonDocument = JsonDocument.Parse(File.ReadAllText(path));
			List<string> list = new List<string>(7500);
			foreach (JsonElement item in jsonDocument.RootElement.GetProperty("chars").EnumerateArray())
			{
				list.Add(item.GetString() ?? "?");
			}
			_chars = list.ToArray();
			_isHan = new bool[_chars.Length];
			_isDigit = new bool[_chars.Length];
			_isLatin = new bool[_chars.Length];
			for (int i = 0; i < _chars.Length; i++)
			{
				string text3 = _chars[i];
				if (text3.Length == 1)
				{
					char c = text3[0];
					_isHan[i] = c >= '一' && c <= '鿿';
					_isDigit[i] = c >= '0' && c <= '9';
					bool[] isLatin = _isLatin;
					int num = i;
					bool flag;
					switch (c)
					{
					case 'A':
					case 'B':
					case 'C':
					case 'D':
					case 'E':
					case 'F':
					case 'G':
					case 'H':
					case 'I':
					case 'J':
					case 'K':
					case 'L':
					case 'M':
					case 'N':
					case 'O':
					case 'P':
					case 'Q':
					case 'R':
					case 'S':
					case 'T':
					case 'U':
					case 'V':
					case 'W':
					case 'X':
					case 'Y':
					case 'Z':
					case 'a':
					case 'b':
					case 'c':
					case 'd':
					case 'e':
					case 'f':
					case 'g':
					case 'h':
					case 'i':
					case 'j':
					case 'k':
					case 'l':
					case 'm':
					case 'n':
					case 'o':
					case 'p':
					case 'q':
					case 'r':
					case 's':
					case 't':
					case 'u':
					case 'v':
					case 'w':
					case 'x':
					case 'y':
					case 'z':
						flag = true;
						break;
					default:
						flag = false;
						break;
					}
					isLatin[num] = flag;
				}
			}
			_session = new InferenceSession(text2);
			_available = _chars.Length != 0;
			int value = _chars.Count(delegate(string text4)
			{
				if (text4.Length == 1)
				{
					char c2 = text4[0];
					if (c2 >= '0')
					{
						return c2 <= '9';
					}
					return false;
				}
				return false;
			});
			int value2 = _chars.Count(delegate(string text4)
			{
				if (text4.Length == 1)
				{
					char c2 = text4[0];
					if (c2 >= '①')
					{
						return c2 <= '⑳';
					}
					return false;
				}
				return false;
			});
			InkProbe.Log($"OCHW loaded chars={_chars.Length} digits={value} circles={value2} per={8}+{10}");
		}
		catch (Exception ex)
		{
			InkProbe.Log("OCHW init fail " + ex.GetType().Name + " " + ex.Message);
			_session = null;
			_available = false;
		}
	}

	public static IReadOnlyList<(string Char, double Prob)> Recognize(IReadOnlyList<InkStroke> strokes, int topK = 8, int? perStrokeOverride = null, bool keepOrder = false, bool digitHint = false)
	{
		Ensure();
		if (!_available || _session == null || strokes.Count == 0)
		{
			return Array.Empty<(string, double)>();
		}
		try
		{
			List<InkStroke> list = new List<InkStroke>(strokes.Count);
			foreach (InkStroke stroke in strokes)
			{
				list.Add(stroke);
			}
			bool flag = false;
			if (!keepOrder && list.Count > 1)
			{
				List<InkStroke> list2 = list.OrderBy((InkStroke s) => s.Id).ToList();
				for (int num = 0; num < list2.Count; num++)
				{
					if ((object)list2[num] != list[num])
					{
						flag = true;
						break;
					}
				}
				if (flag)
				{
					list = list2;
				}
			}
			List<(float, float)[]> list3 = new List<(float, float)[]>(list.Count);
			foreach (InkStroke item in list)
			{
				IReadOnlyList<InkPoint> inkPoints = item.GetInkPoints();
				if (inkPoints.Count != 0)
				{
					(float, float)[] array = new(float, float)[inkPoints.Count];
					for (int num2 = 0; num2 < inkPoints.Count; num2++)
					{
						array[num2] = ((float)inkPoints[num2].Position.X, (float)inkPoints[num2].Position.Y);
					}
					list3.Add(array);
				}
			}
			if (list3.Count == 0)
			{
				return Array.Empty<(string, double)>();
			}
			float[] probs;
			if (perStrokeOverride.HasValue)
			{
				int valueOrDefault = perStrokeOverride.GetValueOrDefault();
				probs = RunOnce(list3, Math.Clamp(valueOrDefault, 2, 200));
			}
			else
			{
				float[] array2 = RunOnce(list3, 8);
				float[] array3 = RunOnce(list3, 10);
				if (array2 == null || array3 == null)
				{
					return Array.Empty<(string, double)>();
				}
				for (int num3 = 0; num3 < array2.Length; num3++)
				{
					array2[num3] = (array2[num3] + array3[num3]) * 0.5f;
				}
				probs = array2;
			}
			if (probs == null)
			{
				return Array.Empty<(string, double)>();
			}
			double num4 = 0.0;
			double num5 = 0.0;
			double num6 = 0.0;
			int num7 = Math.Min(probs.Length, _chars.Length);
			for (int num8 = 0; num8 < num7; num8++)
			{
				float num9 = probs[num8];
				if (_isHan[num8])
				{
					num4 += (double)num9;
				}
				else if (_isDigit[num8])
				{
					num6 += (double)num9;
				}
				else if (_isLatin[num8])
				{
					num5 += (double)num9;
				}
			}
			// 0.9.128：数字优先（把数字候选顶到最前）只在「数字真的占优」时才开。
			// 旧判据是 num6 > 0.0 —— 只要数字有一丁点概率（真机日志里 d 显示 0.00，
			// 实际 0.004）就会把前 5 个数字全排到最前面，哪怕拉丁字母占 0.78 也照顶：
			// 这就是「字母被认成数字」的源头（o→0、l→1、s→5、z→2、b→6、q→9）。
			// 现在两道闸：字母明显占优（l 超过 d 的 1.6 倍）一律按字母出候选；
			// 其余情况要求数字概率既不低（≥0.08）也不输给字母（≥字母*0.95）。
			bool letterWins = num5 > num6 * 1.6 + 0.02;
			bool flag2 = !letterWins && num4 < 0.9 && (digitHint ? (num6 > 0.0) : (num6 >= 0.08 && num6 >= num5 * 0.95));
			List<(string, double)> list4 = new List<(string, double)>(topK);
			if (flag2)
			{
				int[] array4 = new int[num7];
				for (int num10 = 0; num10 < num7; num10++)
				{
					array4[num10] = num10;
				}
				Array.Sort(array4, (int x, int y) => probs[y].CompareTo(probs[x]));
				int[] array5 = array4;
				foreach (int num12 in array5)
				{
					if (_isDigit[num12])
					{
						list4.Add((_chars[num12], probs[num12]));
						if (list4.Count >= Math.Min(5, topK))
						{
							break;
						}
					}
				}
				int num13 = 0;
				array5 = array4;
				foreach (int num14 in array5)
				{
					if (num13 >= 3)
					{
						break;
					}
					if (!_isDigit[num14])
					{
						string ch = _chars[num14];
						if (!list4.Any<(string, double)>(((string Char, double Prob) r) => r.Char == ch))
						{
							list4.Add((ch, probs[num14]));
							num13++;
						}
					}
				}
			}
			else
			{
				int[] array6 = new int[num7];
				for (int num15 = 0; num15 < num7; num15++)
				{
					array6[num15] = num15;
				}
				Array.Sort(array6, (int x, int y) => probs[y].CompareTo(probs[x]));
				for (int num16 = 0; num16 < Math.Min(topK, num7); num16++)
				{
					list4.Add((_chars[array6[num16]], probs[array6[num16]]));
				}
				// 0.9.128：自然顺序里一个数字都没进前列时，把概率最高的两个数字补在表尾。
				// 候选表得同时装得下两种证据：模型说「这是字母」（字母占着前面的位置，
				// 取字时不会再被顶成数字），几何说「这是数字」（s↔5、z↔2 这类同形字，
				// 由 DigitGeometry 按笔形从表尾把它们捞回来）。
				// 注意是补在表尾而不是插到前面：插前面会让「∨ √ ×」这类符号打头的
				// 字母（v、x）又被顺位取成数字。
				if (!list4.Any(((string Char, double Prob) r) => r.Char.Length == 1 && r.Char[0] >= '0' && r.Char[0] <= '9'))
				{
					int num20 = 0;
					foreach (int num21 in array6)
					{
						if (num20 >= 2 || list4.Count >= topK + 2)
						{
							break;
						}
						if (!_isDigit[num21])
						{
							continue;
						}
						string digit = _chars[num21];
						if (list4.Any(((string Char, double Prob) r) => r.Char == digit))
						{
							continue;
						}
						list4.Add((digit, probs[num21]));
						num20++;
					}
				}
			}
			InkProbe.Log($"OCHW ok{(flag2 ? " DIGIT" : "")} strokes={list3.Count} h={num4:F2}/l={num5:F2}/d={num6:F2}" + (flag ? " order=resorted" : "") + " -> [" + string.Join(",", from r in list4.Take(6)
				select r.Item1) + "]");
			return list4;
		}
		catch (Exception ex)
		{
			InkProbe.Log("OCHW recognize fail " + ex.GetType().Name + " " + ex.Message);
			return Array.Empty<(string, double)>();
		}
	}

	private static float[]? RunOnce(List<(float X, float Y)[]> src, int per)
	{
		if (_session == null)
		{
			return null;
		}
		if ((long)src.Count * (long)per > 200)
		{
			per = Math.Max(2, 200 / src.Count);
		}
		List<(float, float)> list = new List<(float, float)>(src.Count * per);
		List<float> list2 = new List<float>(src.Count * per);
		foreach ((float, float)[] item2 in src)
		{
			int num = item2.Length;
			if (num <= per)
			{
				(float, float)[] array = item2;
				foreach ((float, float) item in array)
				{
					list.Add(item);
					list2.Add(1f);
				}
			}
			else
			{
				for (int j = 0; j < per; j++)
				{
					int value = ((per != 1) ? ((int)Math.Round((double)j * (double)(num - 1) / (double)(per - 1))) : 0);
					list.Add(item2[Math.Clamp(value, 0, num - 1)]);
					list2.Add(1f);
				}
			}
			list2[list2.Count - 1] = 0f;
		}
		if (list.Count == 0)
		{
			return null;
		}
		float num2 = float.MaxValue;
		float num3 = float.MaxValue;
		float num4 = float.MinValue;
		float num5 = float.MinValue;
		foreach (var item3 in list)
		{
			if (item3.Item1 < num2)
			{
				(num2, _) = item3;
			}
			if (item3.Item2 < num3)
			{
				num3 = item3.Item2;
			}
			if (item3.Item1 > num4)
			{
				(num4, _) = item3;
			}
			if (item3.Item2 > num5)
			{
				num5 = item3.Item2;
			}
		}
		float num6 = Math.Max(num4 - num2, 1f);
		float num7 = Math.Max(num5 - num3, 1f);
		float[] array2 = new float[1000];
		float[] array3 = new float[200];
		int num8 = Math.Min(list.Count, 200);
		for (int k = 0; k < num8; k++)
		{
			(float, float) tuple3 = ((k > 0) ? list[k - 1] : list[k]);
			array2[k * 5] = (list[k].Item1 - num2) / num6;
			array2[k * 5 + 1] = (list[k].Item2 - num3) / num7;
			array2[k * 5 + 2] = (list[k].Item1 - tuple3.Item1) / num6;
			array2[k * 5 + 3] = (list[k].Item2 - tuple3.Item2) / num7;
			array2[k * 5 + 4] = list2[k];
			array3[k] = 1f;
		}
		DenseTensor<float> value2 = new DenseTensor<float>(new Memory<float>(array2), new int[3] { 1, 200, 5 });
		DenseTensor<float> value3 = new DenseTensor<float>(new Memory<float>(array3), new int[2] { 1, 200 });
		List<NamedOnnxValue> inputs = new List<NamedOnnxValue>
		{
			NamedOnnxValue.CreateFromTensor("input", value2),
			NamedOnnxValue.CreateFromTensor("mask", value3)
		};
		float[] array4;
		using (IDisposableReadOnlyCollection<DisposableNamedOnnxValue> source = _session.Run(inputs))
		{
			array4 = source.First((DisposableNamedOnnxValue r) => r.Name == "logits").AsTensor<float>().ToArray();
		}
		float num9 = float.MinValue;
		float[] array5 = array4;
		foreach (float num10 in array5)
		{
			if (num10 > num9)
			{
				num9 = num10;
			}
		}
		double num11 = 0.0;
		array5 = array4;
		foreach (float num12 in array5)
		{
			num11 += Math.Exp(num12 - num9);
		}
		float[] array6 = new float[_chars.Length];
		for (int num13 = 0; num13 < array6.Length && num13 < array4.Length; num13++)
		{
			array6[num13] = (float)(Math.Exp(array4[num13] - num9) / num11);
		}
		return array6;
	}
}
