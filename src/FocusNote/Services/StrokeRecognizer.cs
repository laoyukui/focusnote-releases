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

	private static readonly object InitGate = new();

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
		if (_probed) return;
		lock (InitGate)
		{
			if (_probed) return;
			EnsureCore();
		}
	}

	private static void EnsureCore()
	{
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
			var (points, reordered) = ExtractPoints(strokes, keepOrder);
			if (points.Count == 0) return Array.Empty<(string, double)>();
			return RecognizePoints(points, topK, perStrokeOverride, reordered, digitHint);
		}
		catch (Exception ex)
		{
			InkProbe.Log("OCHW recognize fail " + ex.GetType().Name + " " + ex.Message);
			return Array.Empty<(string, double)>();
		}
	}

	/// <summary>
	/// 异步识别：InkStroke 必须在调用线程上先抽成点串，ONNX 推理交给线程池，结果回到调用上下文。
	/// 自动美化走这条路，避免每个字两次推理卡住 UI。
	/// </summary>
	public static async Task<IReadOnlyList<(string Char, double Prob)>> RecognizeAsync(
		IReadOnlyList<InkStroke> strokes, int topK = 8, int? perStrokeOverride = null,
		bool keepOrder = false, bool digitHint = false)
	{
		if (strokes.Count == 0) return Array.Empty<(string, double)>();

		List<(float X, float Y)[]> points;
		bool reordered;
		try
		{
			(points, reordered) = ExtractPoints(strokes, keepOrder);
		}
		catch (Exception ex)
		{
			InkProbe.Log("OCHW recognize fail " + ex.GetType().Name + " " + ex.Message);
			return Array.Empty<(string, double)>();
		}

		if (points.Count == 0) return Array.Empty<(string, double)>();

		try
		{
			return await Task.Run<IReadOnlyList<(string Char, double Prob)>>(() =>
			{
				Ensure();
				if (!_available || _session == null) return Array.Empty<(string, double)>();
				return RecognizePoints(points, topK, perStrokeOverride, reordered, digitHint);
			});
		}
		catch (Exception ex)
		{
			InkProbe.Log("OCHW recognize fail " + ex.GetType().Name + " " + ex.Message);
			return Array.Empty<(string, double)>();
		}
	}

	private static (List<(float X, float Y)[]> Points, bool Reordered) ExtractPoints(
		IReadOnlyList<InkStroke> strokes, bool keepOrder)
	{
		List<InkStroke> list = new List<InkStroke>(strokes.Count);
		foreach (InkStroke stroke in strokes) list.Add(stroke);

		bool reordered = false;
		if (!keepOrder && list.Count > 1)
		{
			List<InkStroke> sorted = list.OrderBy((InkStroke s) => s.Id).ToList();
			for (int i = 0; i < sorted.Count; i++)
			{
				if ((object)sorted[i] != list[i])
				{
					reordered = true;
					break;
				}
			}
			if (reordered) list = sorted;
		}

		List<(float X, float Y)[]> points = new List<(float X, float Y)[]>(list.Count);
		foreach (InkStroke stroke in list)
		{
			IReadOnlyList<InkPoint> inkPoints = stroke.GetInkPoints();
			if (inkPoints.Count == 0) continue;

			(float X, float Y)[] array = new (float X, float Y)[inkPoints.Count];
			for (int i = 0; i < inkPoints.Count; i++)
				array[i] = ((float)inkPoints[i].Position.X, (float)inkPoints[i].Position.Y);
			points.Add(array);
		}
		return (points, reordered);
	}

	private static IReadOnlyList<(string Char, double Prob)> RecognizePoints(
		List<(float X, float Y)[]> points, int topK, int? perStrokeOverride,
		bool reordered, bool digitHint)
	{
		float[]? probs;
		if (perStrokeOverride.HasValue)
		{
			int per = perStrokeOverride.GetValueOrDefault();
			probs = RunOnce(points, Math.Clamp(per, 2, 200));
		}
		else
		{
			float[]? a = RunOnce(points, 8);
			float[]? b = RunOnce(points, 10);
			if (a == null || b == null) return Array.Empty<(string, double)>();
			for (int i = 0; i < a.Length; i++) a[i] = (a[i] + b[i]) * 0.5f;
			probs = a;
		}
		if (probs == null) return Array.Empty<(string, double)>();

		double han = 0.0;
		double latin = 0.0;
		double digit = 0.0;
		int count = Math.Min(probs.Length, _chars.Length);
		for (int i = 0; i < count; i++)
		{
			float p = probs[i];
			if (_isHan[i]) han += p;
			else if (_isDigit[i]) digit += p;
			else if (_isLatin[i]) latin += p;
		}

		bool letterWins = latin > digit * 1.6 + 0.02;
		bool digitFirst = !letterWins && han < 0.9 && (digitHint ? digit > 0.0 : digit >= 0.08 && digit >= latin * 0.95);
		List<(string, double)> result = new List<(string, double)>(topK);
		if (digitFirst)
		{
			int[] order = new int[count];
			for (int i = 0; i < count; i++) order[i] = i;
			Array.Sort(order, (x, y) => probs[y].CompareTo(probs[x]));
			foreach (int index in order)
			{
				if (_isDigit[index])
				{
					result.Add((_chars[index], probs[index]));
					if (result.Count >= Math.Min(5, topK)) break;
				}
			}
			int extra = 0;
			foreach (int index in order)
			{
				if (extra >= 3) break;
				if (!_isDigit[index])
				{
					string ch = _chars[index];
					if (!result.Any(r => r.Item1 == ch))
					{
						result.Add((ch, probs[index]));
						extra++;
					}
				}
			}
		}
		else
		{
			int[] order = new int[count];
			for (int i = 0; i < count; i++) order[i] = i;
			Array.Sort(order, (x, y) => probs[y].CompareTo(probs[x]));
			for (int i = 0; i < Math.Min(topK, count); i++)
				result.Add((_chars[order[i]], probs[order[i]]));

			if (!result.Any(r => r.Item1.Length == 1 && r.Item1[0] >= '0' && r.Item1[0] <= '9'))
			{
				int extra = 0;
				foreach (int index in order)
				{
					if (extra >= 2 || result.Count >= topK + 2) break;
					if (!_isDigit[index]) continue;
					string d = _chars[index];
					if (result.Any(r => r.Item1 == d)) continue;
					result.Add((d, probs[index]));
					extra++;
				}
			}
		}

		InkProbe.Log($"OCHW ok{(digitFirst ? " DIGIT" : "")} strokes={points.Count} h={han:F2}/l={latin:F2}/d={digit:F2}" + (reordered ? " order=resorted" : "") + " -> [" + string.Join(",", result.Take(6).Select(r => r.Item1)) + "]");
		return result;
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
