using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.Input.Inking;
using Windows.UI.Input.Inking.Analysis;

namespace FocusNote.Services;

public static class InkBeautify
{
	internal sealed record GeometryDigit(char? Digit, DigitGeometry.Verdict Verdict);
	private readonly record struct StrokeGeom(uint Id, double X, double Y, double W, double H, double Len, double Straight, double Dx, double Dy);

	private readonly record struct Segment(List<InkAnalysisInkWord> Words, Rect Rect);

	private const double CjkFill = 0.86;

	private const double MinFontSize = 9.0;

	private const double MaxFontSize = 160.0;

	private const double MinSegmentScale = 0.78;

	private const double MinLineHeight = 8.0;

	private const double MinShortCharHeight = 8.0;

	private static readonly HashSet<char> _gb2312Yes = new HashSet<char>();

	private static readonly HashSet<char> _gb2312No = new HashSet<char>();

	private static readonly Lock _gb2312Gate = new Lock();

	public static double ViewZoom { get; set; } = 1.0;

	private static double MinDip(double dip)
	{
		return Math.Max(2.5, dip / Math.Clamp(ViewZoom, 1.0, 8.0));
	}

	public static Task<BeautifyResult> RunAsync(Microsoft.UI.Xaml.Controls.InkStrokeContainer container, string font, IReadOnlyCollection<uint>? onlyIds = null, int minHan = 2, IReadOnlyCollection<uint>? excludeIds = null, IReadOnlyCollection<uint>? hardExcludeIds = null, bool selectedByUser = false)
	{
		return RunAsync(container.GetStrokes(), font, onlyIds, minHan, excludeIds, hardExcludeIds, selectedByUser);
	}

	public static async Task<BeautifyResult> RunAsync(IReadOnlyList<InkStroke> strokes, string font, IReadOnlyCollection<uint>? onlyIds = null, int minHan = 2, IReadOnlyCollection<uint>? excludeIds = null, IReadOnlyCollection<uint>? hardExcludeIds = null, bool selectedByUser = false)
	{
		BeautifyResult result = new BeautifyResult();
		// 默认的可靠模式：不再允许未校准的单字首选/数字几何/孤立图形覆盖系统整词结果。
		// selectedByUser 只放宽单字门槛，不恢复那些硬覆盖。
		bool safeMode = AppSettings.BeautifySafeMode;
		bool rowAllowsSingle = false;
		if (strokes.Count == 0)
		{
			return result;
		}
		Dictionary<uint, InkStroke> byId = new Dictionary<uint, InkStroke>(strokes.Count);
		foreach (InkStroke stroke in strokes)
		{
			byId[stroke.Id] = stroke;
		}
		HashSet<uint> consumed = new HashSet<uint>();
		List<InkAnalysisInkDrawing> drawings = new List<InkAnalysisInkDrawing>();
		HashSet<uint> hashSet;
		if (onlyIds == null)
		{
			hashSet = null;
		}
		else
		{
			HashSet<uint> hashSet2 = new HashSet<uint>();
			foreach (uint onlyId in onlyIds)
			{
				hashSet2.Add(onlyId);
			}
			hashSet = hashSet2;
		}
		HashSet<uint> only = hashSet;
		if (excludeIds == null || excludeIds.Count == 0)
		{
			hashSet = null;
		}
		else
		{
			HashSet<uint> hashSet2 = new HashSet<uint>();
			foreach (uint excludeId in excludeIds)
			{
				hashSet2.Add(excludeId);
			}
			hashSet = hashSet2;
		}
		HashSet<uint> exclude = hashSet;
		if (hardExcludeIds == null || hardExcludeIds.Count == 0)
		{
			hashSet = null;
		}
		else
		{
			HashSet<uint> hashSet2 = new HashSet<uint>();
			foreach (uint hardExcludeId in hardExcludeIds)
			{
				hashSet2.Add(hardExcludeId);
			}
			hashSet = hashSet2;
		}
		HashSet<uint> hardExclude = hashSet;
		InkAnalysisRoot analysisRoot;
		try
		{
			InkAnalyzer analyzer = new InkAnalyzer();
			analyzer.AddDataForStrokes(strokes);
			InkAnalysisResult inkAnalysisResult = await analyzer.AnalyzeAsync();
			if (inkAnalysisResult.Status != InkAnalysisStatus.Updated)
			{
				result.Notes.Add($"analyze={inkAnalysisResult.Status}");
				result.TransientFailure = true;
				return result;
			}
			analysisRoot = analyzer.AnalysisRoot;
		}
		catch (Exception ex)
		{
			result.Notes.Add("analyze-fail=" + ex.GetType().Name);
			result.TransientFailure = true;
			return result;
		}
		if ((object)analysisRoot == null)
		{
			result.Notes.Add("root=null");
			result.TransientFailure = true;
			return result;
		}
		Dictionary<InkAnalysisNodeKind, int> dictionary = new Dictionary<InkAnalysisNodeKind, int>();
		foreach (IInkAnalysisNode child in analysisRoot.Children)
		{
			dictionary[child.Kind] = ((!dictionary.TryGetValue(child.Kind, out var value)) ? 1 : (value + 1));
		}
		result.Notes.Add("root=" + string.Join(",", dictionary.Select((KeyValuePair<InkAnalysisNodeKind, int> kv) => $"{kv.Key}:{kv.Value}")));
		foreach (IInkAnalysisNode item7 in Descendants(analysisRoot))
		{
			if (item7 is InkAnalysisInkDrawing item)
			{
				drawings.Add(item);
			}
			else
			{
				if (!(item7 is InkAnalysisLine inkAnalysisLine))
				{
					continue;
				}
				List<InkAnalysisInkWord> list = new List<InkAnalysisInkWord>();
				IReadOnlyList<IInkAnalysisNode> children = inkAnalysisLine.Children;
				if (children != null)
				{
					foreach (IInkAnalysisNode item8 in children)
					{
						if (item8 is InkAnalysisInkWord item2)
						{
							list.Add(item2);
						}
					}
				}
				if (list.Count == 0)
				{
					continue;
				}
				foreach (InkAnalysisInkWord item9 in list)
				{
					IReadOnlyList<uint> strokeIds = item9.GetStrokeIds();
					if (strokeIds == null)
					{
						continue;
					}
					foreach (uint item10 in strokeIds)
					{
						consumed.Add(item10);
					}
				}
				list.Sort((InkAnalysisInkWord a, InkAnalysisInkWord b) => a.BoundingRect.Left.CompareTo(b.BoundingRect.Left));
				List<uint> list2 = new List<uint>();
				foreach (InkAnalysisInkWord item11 in list)
				{
					IReadOnlyList<uint> strokeIds2 = item11.GetStrokeIds();
					if (strokeIds2 != null)
					{
						list2.AddRange(strokeIds2);
					}
				}
				(bool, bool, string) tuple = FormulaMarks(list, list2, byId, checkText: false);
				bool lineHasHan = false;
				foreach (InkAnalysisInkWord item12 in list)
				{
					if ((item12.RecognizedText ?? "").Any(IsHanChar))
					{
						lineHasHan = true;
						break;
					}
				}
				// 环形数字识别依赖单字模型的原始 top-1，没有经过置信度校准；
				// 可靠模式下不得把一段圈形笔画直接变成 ①②③。
				// 1.8.11：只有用户主动套索圈选（selectedByUser）才在可靠模式下恢复圈码提取，
				// 并且只处理整圈都在圈选内的笔画，圈选外的圈码原样保留。
				List<(Rect, char, List<uint>)> list3 = safeMode && !selectedByUser
					? new List<(Rect, char, List<uint>)>()
					: await ExtractRingsAsync(list2, byId, lineHasHan);
				if (selectedByUser && only != null && list3.Count > 0)
				{
					list3 = list3.Where(r => r.Item3.Count > 0 && r.Item3.All(only.Contains)).ToList();
				}
				if (list3.Count > 0)
				{
					foreach (var item13 in list3)
					{
						List<InkStroke> list4 = new List<InkStroke>(item13.Item3.Count);
						foreach (uint item14 in item13.Item3)
						{
							if (byId.TryGetValue(item14, out InkStroke value2))
							{
								list4.Add(value2);
							}
						}
						if (list4.Count == 0)
						{
							continue;
						}
						Rect item3 = item13.Item1;
						double num = Math.Clamp(item3.Height / 0.86, 9.0, 160.0);
						List<TextObject> texts = result.Texts;
						TextObject obj = new TextObject
						{
							Text = item13.Item2.ToString()
						};
						item3 = item13.Item1;
						obj.X = item3.Left;
						item3 = item13.Item1;
						double top = item3.Top;
						item3 = item13.Item1;
						obj.Y = top + item3.Height / 2.0 - num / 2.0;
						obj.Width = num;
						obj.Height = num;
						obj.FontSize = num;
						obj.Font = BeautifyFonts.Resolve(font);
						obj.Argb = DominantArgb(list4);
						texts.Add(obj);
						result.Taken.AddRange(list4);
						result.Rows.Add(list4);
						foreach (InkStroke item15 in list4)
						{
							consumed.Add(item15.Id);
						}
						List<string> notes = result.Notes;
						DefaultInterpolatedStringHandler defaultInterpolatedStringHandler = new DefaultInterpolatedStringHandler(17, 4);
						defaultInterpolatedStringHandler.AppendLiteral("ring '");
						defaultInterpolatedStringHandler.AppendFormatted(item13.Item2);
						defaultInterpolatedStringHandler.AppendLiteral("' n=");
						defaultInterpolatedStringHandler.AppendFormatted(list4.Count);
						defaultInterpolatedStringHandler.AppendLiteral(" ");
						defaultInterpolatedStringHandler.AppendLiteral("at=(");
						(item3, _, _) = item13;
						defaultInterpolatedStringHandler.AppendFormatted(item3.Left, "F0");
						defaultInterpolatedStringHandler.AppendLiteral(",");
						(item3, _, _) = item13;
						defaultInterpolatedStringHandler.AppendFormatted(item3.Top, "F0");
						defaultInterpolatedStringHandler.AppendLiteral(")");
						notes.Add(defaultInterpolatedStringHandler.ToStringAndClear());
					}
					HashSet<uint> ringIds = new HashSet<uint>();
					foreach (var item16 in list3)
					{
						foreach (uint item17 in item16.Item3)
						{
							ringIds.Add(item17);
						}
					}
					list.RemoveAll(delegate(InkAnalysisInkWord w)
					{
						IReadOnlyList<uint> strokeIds4 = w.GetStrokeIds();
						return strokeIds4 != null && strokeIds4.Count > 0 && strokeIds4.All(ringIds.Contains);
					});
					if (list.Count == 0)
					{
						continue;
					}
				}
				if (tuple.Item2 && (!AppSettings.BeautifySingle || list.Count != 1))
				{
					string value3 = string.Concat(list.Select((InkAnalysisInkWord w) => w.RecognizedText ?? ""));
					result.Notes.Add($"skip-formula-line '{value3}' {tuple.Item3} strong-geom");
					continue;
				}
				List<Segment> list5 = SplitVisualRows(list);
				if (list5.Count > 1)
				{
					result.Notes.Add($"split-rows lineWords={list.Count} rows={list5.Count} :: " + string.Join(" / ", list5.Select((Segment r) => $"y={r.Rect.Top:F0}..{r.Rect.Bottom:F0} n={r.Words.Count}")));
				}
				foreach (Segment item18 in list5)
				{
					HashSet<InkAnalysisInkWord> hashSet3 = MarkUntrusted(item18.Words, item18.Rect, byId, NoteWord, selectedByUser);
					int num2 = 0;
					foreach (InkAnalysisInkWord word in item18.Words)
					{
						if (IsWordJoinable(word) && !hashSet3.Contains(word))
						{
							num2++;
						}
					}
					rowAllowsSingle = num2 >= 3;
					List<Segment> list6 = SplitSegments(item18.Words, item18.Rect, only, byId, hashSet3, NoteWord);
					bool flag = list6.Count > 1;
					double rowFont = 0.0;
					double rowCenterY = double.NaN;
					if (flag)
					{
						List<double> list7 = new List<double>(item18.Words.Count);
						List<double> list8 = new List<double>(item18.Words.Count);
						foreach (InkAnalysisInkWord word2 in item18.Words)
						{
							Rect boundingRect = word2.BoundingRect;
							if (boundingRect.Height <= 1.0)
							{
								continue;
							}
							if (!IsHeightExemptPunct(word2.RecognizedText))
							{
								list7.Add(boundingRect.Height);
							}
							list8.Add(boundingRect.Top + boundingRect.Height / 2.0);
						}
						if (list7.Count > 0)
						{
							list7.Sort();
							rowFont = Math.Clamp(list7[list7.Count / 2] / 0.86, 9.0, 160.0);
						}
						if (list8.Count > 0)
						{
							list8.Sort();
							rowCenterY = list8[list8.Count / 2];
						}
					}
					foreach (Segment item19 in list6)
					{
						await TryEmit(item19.Words, item19.Rect, flag, rowFont, rowCenterY);
					}
				}
			}
		}
		List<(List<uint>, Rect)> list9 = new List<(List<uint>, Rect)>();
		foreach (InkAnalysisInkDrawing item20 in drawings)
		{
			IReadOnlyList<uint> strokeIds3 = item20.GetStrokeIds();
			if (strokeIds3 == null)
			{
				continue;
			}
			List<uint> list10 = new List<uint>();
			foreach (uint item21 in strokeIds3)
			{
				if (!consumed.Contains(item21))
				{
					list10.Add(item21);
				}
			}
			if (list10.Count == 0)
			{
				continue;
			}
			Rect boundingRect2 = item20.BoundingRect;
			bool flag2 = false;
			for (int num3 = 0; num3 < list9.Count; num3++)
			{
				(List<uint>, Rect) tuple4 = list9[num3];
				List<uint> item4 = tuple4.Item1;
				Rect item5 = tuple4.Item2;
				double num4 = Math.Min(item5.Right, boundingRect2.Right) - Math.Max(item5.Left, boundingRect2.Left);
				double num5 = Math.Min(item5.Bottom, boundingRect2.Bottom) - Math.Max(item5.Top, boundingRect2.Top);
				bool num6 = num4 >= -0.25 * Math.Max(1.0, Math.Min(item5.Width, boundingRect2.Width));
				bool flag3 = num5 >= -0.25 * Math.Max(1.0, Math.Min(item5.Height, boundingRect2.Height));
				if (num6 && flag3)
				{
					item4.AddRange(list10);
					list9[num3] = (item4, new Rect(Math.Min(item5.Left, boundingRect2.Left), Math.Min(item5.Top, boundingRect2.Top), Math.Max(item5.Right, boundingRect2.Right) - Math.Min(item5.Left, boundingRect2.Left), Math.Max(item5.Bottom, boundingRect2.Bottom) - Math.Min(item5.Top, boundingRect2.Top)));
					flag2 = true;
					break;
				}
			}
			if (!flag2)
			{
				list9.Add((list10, boundingRect2));
			}
		}
		if (list9.Count > 0)
		{
			result.Notes.Add($"drawings={drawings.Count} groups={string.Join("+", list9.Select<(List<uint>, Rect), int>(((List<uint> Ids, Rect Box) g) => g.Ids.Count))}");
		}
		foreach (var item22 in list9)
		{
			await TryDrawingGroup(item22.Item1, item22.Item2);
		}
		return result;
		void Note(string s)
		{
			if (result.Notes.Count < 60)
			{
				result.Notes.Add(s);
			}
		}
		void Note2(string s)
		{
			if (result.Notes.Count < 60)
			{
				result.Notes.Add(s);
			}
		}
		void NoteWord(string s)
		{
			if (result.Notes.Count < 40)
			{
				result.Notes.Add(s);
			}
		}
		string RecognizedWithMemory(InkAnalysisInkWord w)
		{
			string text = w.RecognizedText ?? "";
			if (text.Length != 1)
			{
				return text;
			}
			IReadOnlyList<uint> strokeIds4 = w.GetStrokeIds();
			bool flag4 = strokeIds4 == null;
			if (!flag4)
			{
				int count = strokeIds4.Count;
				bool flag5 = ((count > 12 || count == 0) ? true : false);
				flag4 = flag5;
			}
			if (flag4)
			{
				return text;
			}
			List<InkStroke> list11 = new List<InkStroke>(strokeIds4.Count);
			foreach (uint item23 in strokeIds4)
			{
				if (!byId.TryGetValue(item23, out InkStroke value4))
				{
					return text;
				}
				list11.Add(value4);
			}
			return PersonalGlyphs.TryMatch(list11) ?? text;
		}
		async Task TryDrawingGroup(List<uint> ids, Rect box)
		{
			// InkAnalyzer 已判成“图画”的孤立图形最容易和数字混淆。
			// 旧路径用 loose 几何/单字 top-1 硬转数字甚至规整笔迹；可靠模式一律保持原图。
			// 1.8.11：手动套索时只恢复「几何判定是数字」这一条，且整组笔画都必须在圈选内；
			// 单字 ONNX top-1 覆盖与数字笔迹规整仍只在旧的非可靠模式里可用。
			if (safeMode && (!selectedByUser || (only != null && !ids.All(only.Contains)))) return;
			int num7 = (AppSettings.BeautifySingle ? 16 : 4);
			if (ids.Count >= 1 && ids.Count <= num7)
			{
				foreach (uint id in ids)
				{
					if (consumed.Contains(id))
					{
						return;
					}
				}
				if (hardExclude != null || exclude != null)
				{
					bool flag4 = exclude != null;
					bool flag5 = false;
					foreach (uint id2 in ids)
					{
						if (hardExclude != null && hardExclude.Contains(id2))
						{
							flag5 = true;
							break;
						}
						if (exclude != null && !exclude.Contains(id2))
						{
							flag4 = false;
						}
					}
					if (flag5 || flag4)
					{
						Note2($"skip-pinned-drawing hard={flag5} allOld={flag4} n={ids.Count}");
						return;
					}
				}
				double num8 = MinDip(8.0);
				if (box.Height < num8 && box.Width >= 12.0 && ids.Count <= 2)
				{
					double num9 = (num8 - box.Height) / 2.0;
					box = new Rect(box.Left, box.Top - num9, box.Width, num8);
				}
				if (!(box.Height < num8) && !(box.Width < MinDip(6.0)))
				{
					List<InkStroke> list11 = new List<InkStroke>(ids.Count);
					foreach (uint id3 in ids)
					{
						if (byId.TryGetValue(id3, out InkStroke value4))
						{
							list11.Add(value4);
						}
					}
					if (list11.Count != 0 && list11.Count == ids.Count)
					{
						bool flag6 = true;
						foreach (InkStroke item24 in list11)
						{
							if (!item24.DrawingAttributes.DrawAsHighlighter)
							{
								flag6 = false;
								break;
							}
						}
						if (!flag6)
						{
							IReadOnlyList<(string, double)> readOnlyList = await CharRecognizer.RecognizeScoredAsync(list11);
							List<string> list12 = readOnlyList.Select<(string, double), string>(((string Char, double Prob) c) => c.Char).ToList();
							DigitGeometry.Verdict verdict;
							char? value5 = DigitGeometry.Recognize(list11, list12, out verdict, loose: true);
							if (value5.HasValue)
							{
								double num10 = Math.Clamp(box.Height / 0.86, 9.0, 160.0);
								double width = 0.5 * num10;
								result.Texts.Add(new TextObject
								{
									Text = value5.ToString(),
									X = box.Left,
									Y = box.Top + box.Height / 2.0 - num10 / 2.0,
									Width = width,
									Height = num10,
									FontSize = num10,
									Font = BeautifyFonts.Resolve(font),
									Argb = DominantArgb(list11)
								});
								result.Taken.AddRange(list11);
								result.Rows.Add(list11);
								foreach (InkStroke item25 in list11)
								{
									consumed.Add(item25.Id);
								}
								Note2($"digit-drawing '{value5}' fs={num10:F1} at=({box.Left:F0},{box.Top:F0}) {verdict.Why}");
							}
							else
							{
								if (!safeMode && AppSettings.BeautifySingle)
								{
									string text = CharRecognizer.PickFrom(list12, IsOddHanChar, null);
									double num11 = CharRecognizer.ProbOf(readOnlyList, text);
									if (text != null && num11 < ConfGate(readOnlyList, text))
									{
										Note2($"char-drawing-lowconf '{text}' p={num11:F2} 保持手写");
										text = null;
									}
									if (text != null)
									{
										double num12 = Math.Clamp(box.Height / 0.86, 9.0, 160.0);
										double width2 = ((text.Length == 1 && char.IsDigit(text[0])) ? (0.5 * num12) : num12);
										result.Texts.Add(new TextObject
										{
											Text = text,
											X = box.Left,
											Y = box.Top + box.Height / 2.0 - num12 / 2.0,
											Width = width2,
											Height = num12,
											FontSize = num12,
											Font = BeautifyFonts.Resolve(font),
											Argb = DominantArgb(list11)
										});
										result.Taken.AddRange(list11);
										result.Rows.Add(list11);
										foreach (InkStroke item26 in list11)
										{
											consumed.Add(item26.Id);
										}
										Note2($"char-drawing '{text}' fs={num12:F1} at=({box.Left:F0},{box.Top:F0}) cands=[{string.Join(",", list12.Take(3))}]");
										return;
									}
								}
								if (!safeMode && verdict.LooksLikeDigit)
								{
									List<InkStroke> list13 = new List<InkStroke>(list11.Count);
									foreach (InkStroke item27 in list11)
									{
										IReadOnlyList<InkPoint> readOnlyList2 = DigitGeometry.TidyStroke(item27);
										if (readOnlyList2 == null)
										{
											list13.Clear();
											break;
										}
										InkStrokeBuilder inkStrokeBuilder = new InkStrokeBuilder();
										inkStrokeBuilder.SetDefaultDrawingAttributes(item27.DrawingAttributes);
										list13.Add(inkStrokeBuilder.CreateStrokeFromInkPoints(readOnlyList2, Matrix3x2.Identity));
									}
									if (list13.Count == list11.Count && list13.Count > 0)
									{
										result.TidyPairs.Add(new TidyPair(list11, list13));
										foreach (InkStroke item28 in list11)
										{
											consumed.Add(item28.Id);
										}
										Note2("digit-tidy-drawing " + verdict.Why);
									}
								}
							}
						}
					}
				}
			}
		}
		async Task TryEmit(List<InkAnalysisInkWord> segWords, Rect rect, bool sharedRow, double num34, double num40)
		{
			List<InkAnalysisInkWord> segWords2 = segWords;
			string text = NormalizeText(string.Concat(segWords2.Select(RecognizedWithMemory)));
			List<uint> list11 = new List<uint>();
			foreach (InkAnalysisInkWord item29 in segWords2)
			{
				IReadOnlyList<uint> strokeIds4 = item29.GetStrokeIds();
				if (strokeIds4 != null)
				{
					list11.AddRange(strokeIds4);
				}
			}
			if (list11.Count > 0 && (hardExclude != null || exclude != null))
			{
				bool flag4 = false;
				bool flag5 = exclude != null;
				foreach (uint item30 in list11)
				{
					if (hardExclude != null && hardExclude.Contains(item30))
					{
						flag4 = true;
						break;
					}
					if (exclude != null && !exclude.Contains(item30))
					{
						flag5 = false;
					}
				}
				if (flag4 || flag5)
				{
					Note($"skip-pinned-early hard={flag4} allOld={flag5} n={list11.Count}");
					return;
				}
			}
			bool flag6 = Ink.OrdinalText.HasOrdinalPrefix(text, selectedByUser);
			bool flag7 = false;
			bool flag8 = false;
			// 可靠模式：以下三条都是“系统说是 A，单字 ONNX 或几何说是 B，于是直接采用 B”的高风险覆盖。
			// 原始 softmax 没有在真实设备/用户分布上校准，统一停用；单字仍可由系统整词/行上下文直接给出。
			// 1.8.11：手动套索（selectedByUser）只恢复「几何定族 + 识别器候选定字」严格同族的数字几何；
			// 数字笔迹规整（flag8）与单字 ONNX 首选覆盖仍只在旧的非可靠模式下可用。
			if ((!safeMode || selectedByUser) && segWords2.Count == 1 && text.Length == 1 && !flag6)
			{
				List<InkStroke> list12 = new List<InkStroke>(list11.Count);
				foreach (uint item31 in list11)
				{
					if (byId.TryGetValue(item31, out InkStroke value4))
					{
						list12.Add(value4);
					}
				}
				int count = list12.Count;
				if (count >= 1 && count <= 4)
				{
					IReadOnlyList<(string, double)> readOnlyList = await CharRecognizer.RecognizeScoredAsync(list12, text.Length == 1 && char.IsDigit(text[0]));
					List<string> list13 = readOnlyList.Select<(string, double), string>(((string Char, double Prob) tuple5) => tuple5.Char).ToList();
					DigitGeometry.Verdict verdict;
					char? c = DigitGeometry.Recognize(list12, list13, out verdict);
					new GeometryDigit(c, verdict);
					if (c.HasValue)
					{
						if (c.ToString() != text)
						{
							Note($"digit-geo '{text}' -> '{c}' {verdict.Why}");
							text = c.ToString();
						}
						flag7 = true;
					}
					else if (!safeMode && verdict.LooksLikeDigit && !LooksLikeWord(readOnlyList, text))
					{
						List<InkStroke> list14 = new List<InkStroke>(list12.Count);
						foreach (InkStroke item32 in list12)
						{
							IReadOnlyList<InkPoint> readOnlyList2 = DigitGeometry.TidyStroke(item32);
							if (readOnlyList2 == null)
							{
								list14.Clear();
								break;
							}
							InkStrokeBuilder inkStrokeBuilder = new InkStrokeBuilder();
							inkStrokeBuilder.SetDefaultDrawingAttributes(item32.DrawingAttributes);
							InkStroke item6 = inkStrokeBuilder.CreateStrokeFromInkPoints(readOnlyList2, Matrix3x2.Identity);
							list14.Add(item6);
						}
						if (list14.Count == list12.Count && list14.Count > 0)
						{
							result.TidyPairs.Add(new TidyPair(list12, list14));
							Note("digit-tidy '" + text + "' " + verdict.Why);
							flag8 = true;
						}
					}
					else if (verdict.LooksLikeDigit)
					{
						Note($"digit-keep '{text}' 模型给的是字 [{string.Join(",", list13.Take(3))}] {verdict.Why}");
					}
				}
			}
			if (flag8)
			{
				return;
			}
			bool flag9 = flag7;
			if (!flag7 && !safeMode)
			{
				string? text2 = await ShortPreferredText(text, segWords2, list11, byId);
				if (text2 != null)
				{
					if (text2 != text)
					{
						Note($"single-pick '{text}' -> '{text2}'");
						text = text2;
					}
					flag9 = true;
				}
				else
				{
					flag9 = await DoubleCheckedShort(text, list11, byId);
				}
			}
			// onlyIds 现在也用于自动模式的“目标笔迹”（其余笔迹只作行上下文），
			// 不能再因此把单字门槛放宽到 1；只有用户主动圈选才放宽。
			int num7 = ((selectedByUser || flag6 || rowAllowsSingle || flag9) ? 1 : minHan);
			bool num8 = AppSettings.BeautifySingle && flag9 && segWords2.Count == 1;
			string why = "";
			if (!num8 && ShouldSkipForFormula(segWords2, list11, byId, num7, out why))
			{
				Note($"skip-formula text='{text}' {why} :: {Detail()}");
				return;
			}
			bool flag10 = IsBeautifiableText(text, num7);
			if (!flag10)
			{
				Note($"skip words={segWords2.Count} text='{text}' text={flag10} :: {Detail()}");
				return;
			}
			if (rect.Height < MinDip(8.0))
			{
				Note($"skip-low text='{text}' h={rect.Height:F0} :: {Detail()}");
				return;
			}
			int num9 = text.Count((char ch) => ch >= '一' && ch <= '鿿');
			int num10 = text.Count((char ch) => ch >= '0' && ch <= '9');
			// 0.9.128：字母也算实字。只数汉字+数字的话，「v」「F=ma」这类整段
			// solid=0，会直接落到 skip-aspect，永远美化不出来。
			int num11 = num9 + num10 + text.Count(CharRecognizer.IsLatinLetter);
			double num12 = ((rect.Height <= 0.0) ? 0.0 : (rect.Width / rect.Height));
			double num13 = (flag9 ? ((double)num11 * 8.0) : ((double)num11 * 3.0));
			int num14;
			double num15;
			if (AppSettings.BeautifySingle && flag9 && segWords2.Count == 1)
			{
				num14 = ((text.Length == 1) ? 1 : 0);
				if (num14 != 0)
				{
					num15 = 0.0;
					goto IL_078d;
				}
			}
			else
			{
				num14 = 0;
			}
			num15 = (double)num11 * 0.25;
			goto IL_078d;
			IL_078d:
			double num16 = num15;
			if (num14 != 0)
			{
				num13 = double.MaxValue;
			}
			if (num11 == 0 || num12 < num16 || num12 > num13)
			{
				Note($"skip-aspect text='{text}' solid={num11} aspect={num12:F2} rect={rect.Width:F0}x{rect.Height:F0} :: {Detail()}");
			}
			else
			{
				bool flag11 = false;
				string value5 = "";
				double num17 = double.MaxValue;
				bool flag12 = num11 <= 2;
				double num18 = MedianHeight(segWords2);
				double num19 = 0.0;
				double num20 = double.MaxValue;
				double num21 = (flag12 ? 0.45 : 0.3);
				double num22 = (flag12 ? 2.2 : 3.0);
				foreach (InkAnalysisInkWord item33 in segWords2)
				{
					Rect boundingRect3 = item33.BoundingRect;
					if (!(boundingRect3.Height <= 1.0))
					{
						double num23 = boundingRect3.Width / boundingRect3.Height;
						int num24 = item33.GetStrokeIds()?.Count ?? 0;
						bool flag13 = num24 > 0 && num24 <= 2 && (num23 > 2.6 || num23 < 0.42);
						if (!flag13 && (num23 < num21 || num23 > num22))
						{
							flag11 = true;
							value5 = $"'{item33.RecognizedText}' {boundingRect3.Width:F0}x{boundingRect3.Height:F0} ar={num23:F2} n={num24}";
							break;
						}
						if (!IsHeightExemptPunct(item33.RecognizedText) && boundingRect3.Height < num17)
						{
							num17 = boundingRect3.Height;
						}
						if (!flag13 && !IsHeightExemptPunct(item33.RecognizedText) && (!(num18 > 0.0) || !(boundingRect3.Height < num18 * 0.5)))
						{
							if (boundingRect3.Height > num19)
							{
								num19 = boundingRect3.Height;
							}
							if (boundingRect3.Height < num20)
							{
								num20 = boundingRect3.Height;
							}
						}
					}
				}
				double num25 = ((num20 > 0.0 && num20 < double.MaxValue) ? (num19 / num20) : 0.0);
				double num26 = (flag12 ? 2.4 : 3.2);
				if (!flag9 && !(flag6 && selectedByUser) && ((flag12 && flag11) || num25 > num26))
				{
					Note($"skip-shape text='{text}' han={num9} odd={flag11} {value5} ratio={num25:F2} :: {Detail()}");
				}
				else
				{
					if (num11 <= 2)
					{
						double num27 = MinDip(8.0);
						if (num17 > 0.0 && num17 < num27)
						{
							Note($"skip-short text='{text}' h={num17:F0}<{num27:F1}");
							return;
						}
						bool flag14 = false;
						bool flag15 = false;
						if (!flag9)
						{
							string text3 = string.Join(",", segWords2.Select(delegate(InkAnalysisInkWord w)
							{
								Rect boundingRect4 = w.BoundingRect;
								int value7 = w.GetStrokeIds()?.Count ?? (-1);
								return $"{value7}p/{boundingRect4.Width:F0}x{boundingRect4.Height:F0}";
							}));
							Note("2w text='" + text + "' " + text3);
							foreach (InkAnalysisInkWord item34 in segWords2)
							{
								int num28 = item34.GetStrokeIds()?.Count ?? 0;
								int num29 = (IsLightText(item34.RecognizedText) ? 1 : 2);
								if (num28 < num29)
								{
									flag14 = true;
									break;
								}
								if (num28 >= 3)
								{
									flag15 = true;
								}
							}
							if (num10 >= 2 || (num10 >= 1 && segWords2.Count >= 2))
							{
								flag15 = true;
							}
							// 1.8.11：手动套索圈中的序号前缀（"1."、"（1）"、"一、"）已由 HasOrdinalPrefix
							// 做过结构确认；系统把它切成单个词时凑不出「富笔画」，不能再一票否决。
							if (flag6 && selectedByUser)
							{
								flag15 = true;
							}
							if (flag14 || !flag15)
							{
								Note($"skip-thin text='{text}' thin={flag14} rich={flag15}");
								return;
							}
						}
						else
						{
							Note("2w-verified text='" + text + "' (双识别器确认，免 thin/rich)");
						}
					}
					List<uint> list15 = new List<uint>();
					foreach (InkAnalysisInkWord item35 in segWords2)
					{
						IReadOnlyList<uint> strokeIds5 = item35.GetStrokeIds();
						if (strokeIds5 != null)
						{
							list15.AddRange(strokeIds5);
						}
					}
					if (only != null)
					{
						list15.RemoveAll((uint id) => !only.Contains(id));
					}
					if (list15.Count != 0)
					{
						double num30 = (double)list15.Count / (double)num11;
						double num31 = (flag9 ? 1.0 : ((num10 <= 0) ? ((num9 <= 2) ? 3.0 : 2.2) : ((num11 <= 2) ? 1.0 : 1.4)));
						// 1.8.11：套索圈中的序号前缀按「每实字 1 笔」起算（「一、」只有 2 笔，
						// 原先按汉字 3 笔/字的下限会被 skip-strokes 误杀）。
						if (flag6 && selectedByUser)
						{
							num31 = 1.0;
						}
						if (num30 < num31 || num30 > 40.0)
						{
							Note($"skip-strokes text='{text}' perChar={num30:F1} min={num31:F1} :: {Detail()}");
						}
						else
						{
							if (hardExclude != null || exclude != null)
							{
								bool flag16 = false;
								bool flag17 = exclude != null;
								foreach (uint item36 in list15)
								{
									if (hardExclude != null && hardExclude.Contains(item36))
									{
										flag16 = true;
										break;
									}
									if (exclude != null && !exclude.Contains(item36))
									{
										flag17 = false;
									}
								}
								if (flag16 || (flag17 && exclude != null))
								{
									Note($"skip-pinned text='{text}' hard={flag16} allOld={flag17}");
									return;
								}
							}
							List<InkStroke> list16 = new List<InkStroke>(list15.Count);
							foreach (uint item37 in list15)
							{
								if (byId.TryGetValue(item37, out InkStroke value6))
								{
									list16.Add(value6);
								}
							}
							if (list16.Count != 0)
							{
								bool flag18 = true;
								foreach (InkStroke item38 in list16)
								{
									if (!item38.DrawingAttributes.DrawAsHighlighter)
									{
										flag18 = false;
										break;
									}
								}
								if (!flag18)
								{
									List<double> list17 = new List<double>(segWords2.Count);
									foreach (InkAnalysisInkWord item39 in segWords2)
									{
										if (item39.BoundingRect.Height > 1.0 && !IsHeightExemptPunct(item39.RecognizedText))
										{
											list17.Add(item39.BoundingRect.Height);
										}
									}
									if (list17.Count != 0)
									{
										list17.Sort();
										double num32 = list17[list17.Count / 2];
										double num33 = ((sharedRow && num34 > 0.0) ? num34 : Math.Clamp(num32 / 0.86, 9.0, 160.0));
										// 用实际字体度量排版，不再把 Latin/数字一律当 0.5em、汉字一律当 1em。
										// 度量失败（非 UI 线程/字体服务暂不可用）才退回旧的 em 估算。
										string resolvedFont = BeautifyFonts.Resolve(font);
										double Measure(string probeText, double probeSize)
										{
											double measured = MeasureTextWidth(probeText, resolvedFont, probeSize);
											if (measured > 0.0) return measured;
											double em = 0.0;
											foreach (char c2 in probeText) em += ((c2 < '⺀') ? 0.5 : 1.0);
											return em * probeSize;
										}
										double num36 = Measure(text, num33);
										if (num36 > 0.0)
										{
											if (sharedRow && rect.Width > 0.0)
											{
												double num37 = rect.Width * 0.97;
												if (num36 > num37)
												{
													double num38 = num37 / num36;
													if (!(num38 >= 0.78) || !(num33 * num38 >= 9.0))
													{
														Note($"skip-overlap text='{text}' need={num36:F0} room={num37:F0} scale={num38:F2} :: 保持手写，不硬挤");
														return;
													}
													num33 *= num38;
													// 缩放后重新量真实宽度；线性缩放只作判定，最终仍以字体度量回填。
													num36 = Measure(text, num33);
													Note($"fit-seg text='{text}' scale={num38:F2} fs={num33:F1}");
												}
											}
											double left = rect.Left;
											double num39 = ((sharedRow && !double.IsNaN(num40)) ? num40 : (rect.Top + rect.Height / 2.0));
											result.Texts.Add(new TextObject
											{
												Text = text,
												X = left,
												Y = num39 - num33 / 2.0,
												Width = num36,
												Height = num33,
												FontSize = num33,
												Font = resolvedFont,
												Argb = DominantArgb(list16),
												FitWidth = Math.Max(1.0, rect.Width * 0.97),
												FitFontSize = num33
											});
											result.Taken.AddRange(list16);
											result.Rows.Add(list16);
											result.Notes.Add($"line='{text}' fs={num33:F1} at=({left:F0},{num39:F0}) rectW={rect.Width:F0} textW={num36:F0} n={segWords2.Count} shared={sharedRow}");
										}
									}
								}
							}
						}
					}
				}
			}
			string Detail()
			{
				StringBuilder stringBuilder = new StringBuilder();
				foreach (InkAnalysisInkWord item40 in segWords2)
				{
					Rect boundingRect4 = item40.BoundingRect;
					double value7 = ((boundingRect4.Height > 0.5) ? (boundingRect4.Width / boundingRect4.Height) : 0.0);
					int value8 = item40.GetStrokeIds()?.Count ?? (-1);
					if (stringBuilder.Length > 0)
					{
						stringBuilder.Append(" | ");
					}
					StringBuilder stringBuilder2 = stringBuilder;
					StringBuilder.AppendInterpolatedStringHandler handler = new StringBuilder.AppendInterpolatedStringHandler(11, 5, stringBuilder2);
					handler.AppendLiteral("'");
					handler.AppendFormatted(item40.RecognizedText);
					handler.AppendLiteral("' ");
					handler.AppendFormatted(boundingRect4.Width, "F0");
					handler.AppendLiteral("x");
					handler.AppendFormatted(boundingRect4.Height, "F0");
					handler.AppendLiteral(" ar=");
					handler.AppendFormatted(value7, "F2");
					handler.AppendLiteral(" n=");
					handler.AppendFormatted(value8);
					stringBuilder2.Append(ref handler);
				}
				return stringBuilder.ToString();
			}
		}
	}

	private static List<StrokeGeom> GeomsOf(IEnumerable<uint> ids, Dictionary<uint, InkStroke> byId)
	{
		List<StrokeGeom> list = new List<StrokeGeom>();
		foreach (uint id in ids)
		{
			if (!byId.TryGetValue(id, out InkStroke value))
			{
				continue;
			}
			IReadOnlyList<InkPoint> inkPoints = value.GetInkPoints();
			if (inkPoints.Count < 2)
			{
				continue;
			}
			double num = double.MaxValue;
			double num2 = double.MaxValue;
			double num3 = double.MinValue;
			double num4 = double.MinValue;
			double num5 = 0.0;
			Point? point = null;
			foreach (InkPoint item in inkPoints)
			{
				Point position = item.Position;
				if (position.X < num)
				{
					num = position.X;
				}
				if (position.Y < num2)
				{
					num2 = position.Y;
				}
				if (position.X > num3)
				{
					num3 = position.X;
				}
				if (position.Y > num4)
				{
					num4 = position.Y;
				}
				if (point.HasValue)
				{
					Point valueOrDefault = point.GetValueOrDefault();
					double num6 = position.X - valueOrDefault.X;
					double num7 = position.Y - valueOrDefault.Y;
					num5 += Math.Sqrt(num6 * num6 + num7 * num7);
				}
				point = position;
			}
			Point position2 = inkPoints[0].Position;
			Point position3 = inkPoints[inkPoints.Count - 1].Position;
			double num8 = position3.X - position2.X;
			double num9 = position3.Y - position2.Y;
			double num10 = Math.Sqrt(num8 * num8 + num9 * num9);
			list.Add(new StrokeGeom(id, num, num2, num3 - num, num4 - num2, num5, (num5 > 0.0) ? (num10 / num5) : 0.0, num8, num9));
		}
		return list;
	}

	private static (bool Found, bool Strong, string Why) FormulaMarks(IReadOnlyList<InkAnalysisInkWord> words, IEnumerable<uint> ids, Dictionary<uint, InkStroke> byId, bool checkText = true)
	{
		if (checkText)
		{
			foreach (InkAnalysisInkWord word in words)
			{
				string recognizedText = word.RecognizedText;
				if (string.IsNullOrEmpty(recognizedText))
				{
					continue;
				}
				string text = recognizedText;
				foreach (char c in text)
				{
					if (IsMathChar(c))
					{
						return (Found: true, Strong: true, Why: $"text='{recognizedText}' ch='{c}'");
					}
				}
			}
		}
		List<StrokeGeom> list = GeomsOf(ids, byId);
		if (list.Count == 0)
		{
			return (Found: false, Strong: false, Why: "");
		}
		List<double> list2 = new List<double>();
		foreach (InkAnalysisInkWord word2 in words)
		{
			if (word2.BoundingRect.Height > 2.0)
			{
				list2.Add(word2.BoundingRect.Height);
			}
		}
		list2.Sort();
		double num = ((list2.Count > 0) ? list2[list2.Count / 2] : 0.0);
		if (num <= 0.0)
		{
			return (Found: false, Strong: false, Why: "");
		}
		Dictionary<uint, InkAnalysisInkWord> dictionary = new Dictionary<uint, InkAnalysisInkWord>();
		foreach (InkAnalysisInkWord word3 in words)
		{
			IReadOnlyList<uint> strokeIds = word3.GetStrokeIds();
			if (strokeIds == null)
			{
				continue;
			}
			foreach (uint item in strokeIds)
			{
				dictionary[item] = word3;
			}
		}
		List<StrokeGeom> list3 = new List<StrokeGeom>();
		bool flag = false;
		foreach (StrokeGeom item2 in list)
		{
			bool flag2 = Math.Abs(item2.Dy) <= Math.Max(2.0, Math.Abs(item2.Dx) * 0.25);
			bool flag3 = item2.H <= Math.Max(3.0, num * 0.3);
			bool flag4 = item2.W >= Math.Max(6.0, num * 0.35);
			bool flag5 = item2.W >= 3.0 * Math.Max(1.0, item2.H);
			if (!(item2.Straight >= 0.85 && flag2 && flag3 && flag4 && flag5) || !dictionary.TryGetValue(item2.Id, out var value))
			{
				continue;
			}
			Rect boundingRect = value.BoundingRect;
			bool num2 = (value.GetStrokeIds()?.Count ?? 0) <= 2 && boundingRect.Height <= Math.Max(5.0, num * 0.3);
			bool flag6 = boundingRect.Width > 0.0 && item2.W >= boundingRect.Width * 1.25;
			if (num2 || flag6)
			{
				list3.Add(item2);
				if (flag6)
				{
					flag = true;
				}
			}
		}
		if (flag)
		{
			return (Found: true, Strong: true, Why: $"fraction-bar h={num:F0}");
		}
		if (list3.Count >= 2)
		{
			return (Found: true, Strong: true, Why: $"equal-sign bars={list3.Count} h={num:F0}");
		}
		foreach (StrokeGeom item3 in list)
		{
			if (item3.Straight >= 0.88 && item3.Len >= num * 1.6 && (item3.W >= num * 1.3 || item3.H >= num * 1.3))
			{
				return (Found: true, Strong: true, Why: $"long-line {item3.W:F0}x{item3.H:F0} len={item3.Len:F0} h={num:F0}");
			}
		}
		foreach (StrokeGeom item4 in list)
		{
			double num3 = ((Math.Abs(item4.Dx) > 1.0) ? (Math.Abs(item4.Dy) / Math.Abs(item4.Dx)) : 99.0);
			if (item4.Straight >= 0.9 && num3 >= 0.3 && num3 <= 3.0 && item4.Len >= num * 1.4)
			{
				return (Found: true, Strong: false, Why: $"slash {item4.W:F0}x{item4.H:F0} len={item4.Len:F0} h={num:F0}");
			}
		}
		if (list3.Count == 1)
		{
			return (Found: true, Strong: false, Why: $"bar {list3[0].W:F0}x{list3[0].H:F0} h={num:F0}");
		}
		return (Found: false, Strong: false, Why: "");
	}

	private static bool ShouldSkipForFormula(IReadOnlyList<InkAnalysisInkWord> words, IEnumerable<uint> ids, Dictionary<uint, InkStroke> byId, int minHan, out string why)
	{
		why = "";
		(bool, bool, string) tuple = FormulaMarks(words, ids, byId);
		if (tuple.Item2)
		{
			why = tuple.Item3 + " strong";
			return true;
		}
		string text = string.Concat(words.Select((InkAnalysisInkWord w) => w.RecognizedText ?? ""));
		int num = text.Count(IsSolidChar);
		if (num < minHan)
		{
			why = $"too-short solid={num} min={minHan} text='{text}'";
			return true;
		}
		if (num < 2 && tuple.Item1)
		{
			why = tuple.Item3 + " short-fragment";
			return true;
		}
		return false;
	}

	private static bool IsMathChar(char ch)
	{
		bool flag;
		switch (ch)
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
		if (flag)
		{
			return true;
		}
		if (ch >= 'Ͱ' && ch <= 'Ͽ')
		{
			return true;
		}
		switch (ch)
		{
		case '%':
		case '*':
		case '+':
		case '-':
		case '/':
		case '<':
		case '=':
		case '>':
		case '\\':
		case '^':
		case '~':
		case '°':
		case '±':
		case '×':
		case '÷':
		case '′':
		case '″':
		case '←':
		case '↑':
		case '→':
		case '↓':
		case '⇒':
		case '∈':
		case '∑':
		case '√':
		case '∝':
		case '∞':
		case '∠':
		case '∫':
		case '∴':
		case '∵':
		case '≈':
		case '≠':
		case '⊥':
			return true;
		default:
			return false;
		}
	}

	private static List<Segment> SplitVisualRows(List<InkAnalysisInkWord> words)
	{
		List<Segment> rows = new List<Segment>();
		if (words.Count == 0)
		{
			return rows;
		}
		List<InkAnalysisInkWord> list = words.OrderBy((InkAnalysisInkWord w) => w.BoundingRect.Top + w.BoundingRect.Height / 2.0).ToList();
		List<InkAnalysisInkWord> cur = new List<InkAnalysisInkWord>();
		foreach (InkAnalysisInkWord item in list)
		{
			Rect boundingRect = item.BoundingRect;
			double num = boundingRect.Top + boundingRect.Height / 2.0;
			if (cur.Count > 0)
			{
				double num2 = MedianCenterY(cur);
				double num3 = MedianHeight(cur);
				double num4 = Math.Max(6.0, num3 * 0.85);
				if (Math.Abs(num - num2) > num4)
				{
					Flush();
				}
			}
			cur.Add(item);
		}
		Flush();
		foreach (Segment item2 in rows)
		{
			item2.Words.Sort((InkAnalysisInkWord a, InkAnalysisInkWord b) => a.BoundingRect.Left.CompareTo(b.BoundingRect.Left));
		}
		return rows;
		void Flush()
		{
			if (cur.Count != 0)
			{
				rows.Add(new Segment(cur.ToList(), UnionRect(cur)));
				cur.Clear();
			}
		}
	}

	private static double MedianCenterY(List<InkAnalysisInkWord> words)
	{
		List<double> list = new List<double>(words.Count);
		foreach (InkAnalysisInkWord word in words)
		{
			Rect boundingRect = word.BoundingRect;
			list.Add(boundingRect.Top + boundingRect.Height / 2.0);
		}
		if (list.Count == 0)
		{
			return 0.0;
		}
		list.Sort();
		return list[list.Count / 2];
	}

	private static List<Segment> SplitSegments(List<InkAnalysisInkWord> words, Rect lineRect, HashSet<uint>? only, Dictionary<uint, InkStroke> byId, HashSet<InkAnalysisInkWord>? untrusted = null, Action<string>? note = null)
	{
		List<Segment> segs = new List<Segment>(2);
		List<InkAnalysisInkWord> run = new List<InkAnalysisInkWord>();
		double medH = MedianHeight(words);
		for (int i = 0; i < words.Count; i++)
		{
			InkAnalysisInkWord inkAnalysisInkWord = words[i];
			bool merged;
			string why;
			bool flag = LooksLikeLoop(inkAnalysisInkWord, byId, out merged, out why);
			if (flag && merged)
			{
				note?.Invoke("skip-loop-merged '" + inkAnalysisInkWord.RecognizedText + "' " + why);
				Flush();
				continue;
			}
			if (flag)
			{
				note?.Invoke("skip-loop '" + inkAnalysisInkWord.RecognizedText + "' " + why);
			}
			bool flag2 = !IsSeqPunctText(inkAnalysisInkWord.RecognizedText) || HasAdjacentDigit(words, i, medH);
			if (IsWordJoinable(inkAnalysisInkWord) && !flag && flag2 && (untrusted == null || !untrusted.Contains(inkAnalysisInkWord)) && (only == null || IsWordSelected(inkAnalysisInkWord, only)))
			{
				run.Add(inkAnalysisInkWord);
			}
			else
			{
				Flush();
			}
		}
		Flush();
		return segs;
		void Flush()
		{
			if (run.Count != 0)
			{
				Rect rect = ((run.Count == words.Count) ? lineRect : UnionRect(run));
				segs.Add(new Segment(run.ToList(), rect));
				run.Clear();
			}
		}
	}

	private static bool HasAdjacentDigit(List<InkAnalysisInkWord> words, int index, double medH)
	{
		Rect boundingRect = words[index].BoundingRect;
		double num = Math.Max(8.0, medH * 1.5);
		for (int i = index - 1; i <= index + 1; i += 2)
		{
			if (i >= 0 && i < words.Count && IsDigitText(words[i].RecognizedText))
			{
				Rect boundingRect2 = words[i].BoundingRect;
				double num2 = ((i < index) ? (boundingRect.Left - boundingRect2.Right) : (boundingRect2.Left - boundingRect.Right));
				if (num2 <= num && num2 >= 0.0 - num)
				{
					return true;
				}
			}
		}
		return false;
	}

	private static bool LooksLikeLoop(InkAnalysisInkWord word, Dictionary<uint, InkStroke> byId, out bool merged, out string why)
	{
		merged = false;
		why = "n/a";
		IReadOnlyList<uint> strokeIds = word.GetStrokeIds();
		if (strokeIds == null || strokeIds.Count == 0)
		{
			why = "no-ids";
			return false;
		}
		Rect boundingRect = word.BoundingRect;
		if (boundingRect.Width <= 3.0 || boundingRect.Height <= 3.0)
		{
			why = $"tiny {boundingRect.Width:F0}x{boundingRect.Height:F0}";
			return false;
		}
		double num = boundingRect.Width / boundingRect.Height;
		if ((num < 0.45 || num > 2.2) ? true : false)
		{
			why = $"n={strokeIds.Count} ar={num:F2}";
			return false;
		}
		double value = Math.Sqrt(boundingRect.Width * boundingRect.Width + boundingRect.Height * boundingRect.Height);
		double value2 = double.MaxValue;
		double value3 = 0.0;
		double num2 = 0.0;
		double num3 = 0.0;
		int value4 = 0;
		double value5 = 0.0;
		foreach (uint item in strokeIds)
		{
			if (!byId.TryGetValue(item, out InkStroke value6))
			{
				continue;
			}
			IReadOnlyList<InkPoint> inkPoints = value6.GetInkPoints();
			if (inkPoints.Count < 6)
			{
				continue;
			}
			Point position = inkPoints[0].Position;
			Point position2 = inkPoints[inkPoints.Count - 1].Position;
			double num4 = position2.X - position.X;
			double num5 = position2.Y - position.Y;
			double num6 = Math.Sqrt(num4 * num4 + num5 * num5);
			double num7 = double.MaxValue;
			double num8 = double.MaxValue;
			double num9 = double.MinValue;
			double num10 = double.MinValue;
			double num11 = 0.0;
			double num12 = 0.0;
			Point? point = null;
			foreach (InkPoint item2 in inkPoints)
			{
				Point position3 = item2.Position;
				if (position3.X < num7)
				{
					num7 = position3.X;
				}
				if (position3.Y < num8)
				{
					num8 = position3.Y;
				}
				if (position3.X > num9)
				{
					num9 = position3.X;
				}
				if (position3.Y > num10)
				{
					num10 = position3.Y;
				}
				if (point.HasValue)
				{
					Point valueOrDefault = point.GetValueOrDefault();
					double num13 = position3.X - valueOrDefault.X;
					double num14 = position3.Y - valueOrDefault.Y;
					num11 += Math.Sqrt(num13 * num13 + num14 * num14);
					num12 += valueOrDefault.X * position3.Y - position3.X * valueOrDefault.Y;
				}
				point = position3;
			}
			num12 += point.Value.X * position.Y - position.X * point.Value.Y;
			double num15 = num9 - num7;
			double num16 = num10 - num8;
			double num17 = Math.Sqrt(num15 * num15 + num16 * num16);
			if (!(num17 <= 0.0))
			{
				double num18 = ((boundingRect.Width <= 0.0) ? 0.0 : (num15 / boundingRect.Width));
				double num19 = ((boundingRect.Height <= 0.0) ? 0.0 : (num16 / boundingRect.Height));
				double num20 = num6 / num17;
				double num21 = num11 / num17;
				double num22 = ((num15 * num16 > 0.0) ? (Math.Abs(num12) / 2.0 / (num15 * num16)) : 0.0);
				if (num18 * num19 > num2 * num3)
				{
					num2 = num18;
					num3 = num19;
					value2 = num20;
					value3 = num21;
					value4 = inkPoints.Count;
					value5 = num22;
				}
				bool flag = num18 >= 0.72 && num19 >= 0.72 && num21 >= 2.0 && num22 >= 0.4;
				bool flag2 = num20 <= 0.2 && num21 >= 1.5 && (num18 >= 0.6 || num19 >= 0.6) && num22 >= 0.4;
				if (flag || flag2)
				{
					merged = num18 < 0.6 || num19 < 0.6;
					why = $"loop pts={inkPoints.Count} gap={num20:F2} len={num21:F2} area={num22:F2} fill={num18:F2}x{num19:F2} kind={(flag ? "flood" : "closed")}" + (merged ? " merged" : "");
					return true;
				}
			}
		}
		why = $"n={strokeIds.Count} pts={value4} gap={value2:F2} len={value3:F2} area={value5:F2} fill={num2:F2}x{num3:F2} diag={value:F0}";
		return false;
	}

	private static bool IsWordJoinable(InkAnalysisInkWord word)
	{
		string recognizedText = word.RecognizedText;
		if (string.IsNullOrEmpty(recognizedText))
		{
			return false;
		}
		string text = recognizedText;
		foreach (char c in text)
		{
			if (!char.IsWhiteSpace(c) && !IsTextChar(c))
			{
				return false;
			}
		}
		return true;
	}

	private static bool IsWordSelected(InkAnalysisInkWord word, HashSet<uint> only)
	{
		IReadOnlyList<uint> strokeIds = word.GetStrokeIds();
		if (strokeIds == null || strokeIds.Count == 0)
		{
			return false;
		}
		int num = 0;
		foreach (uint item in strokeIds)
		{
			if (only.Contains(item))
			{
				num++;
			}
		}
		// 必须整词的全部笔画都在圈选内。旧版 60% 就通过，随后又只删圈中的笔画，
		// 会得到“整词印刷体 + 未圈残笔”的重影；TidyPairs 还可能改到圈外笔迹。
		return num == strokeIds.Count;
	}

	private static double MedianHeight(List<InkAnalysisInkWord> words)
	{
		List<double> list = new List<double>(words.Count);
		foreach (InkAnalysisInkWord word in words)
		{
			double height = word.BoundingRect.Height;
			if (height > 1.0)
			{
				list.Add(height);
			}
		}
		if (list.Count == 0)
		{
			return 0.0;
		}
		list.Sort();
		return list[list.Count / 2];
	}

	private static Rect UnionRect(List<InkAnalysisInkWord> words)
	{
		double num = double.MaxValue;
		double num2 = double.MaxValue;
		double num3 = double.MinValue;
		double num4 = double.MinValue;
		foreach (InkAnalysisInkWord word in words)
		{
			Rect boundingRect = word.BoundingRect;
			if (!(boundingRect.Width <= 0.0) || !(boundingRect.Height <= 0.0))
			{
				if (boundingRect.Left < num)
				{
					num = boundingRect.Left;
				}
				if (boundingRect.Top < num2)
				{
					num2 = boundingRect.Top;
				}
				if (boundingRect.Right > num3)
				{
					num3 = boundingRect.Right;
				}
				if (boundingRect.Bottom > num4)
				{
					num4 = boundingRect.Bottom;
				}
			}
		}
		if (!(num > num3) && !(num2 > num4))
		{
			return new Rect(num, num2, num3 - num, num4 - num2);
		}
		return new Rect(0f, 0f, 0f, 0f);
	}

	private static IEnumerable<IInkAnalysisNode> Descendants(IInkAnalysisNode node)
	{
		IReadOnlyList<IInkAnalysisNode> children = node.Children;
		if (children == null)
		{
			yield break;
		}
		foreach (IInkAnalysisNode child in children)
		{
			yield return child;
			foreach (IInkAnalysisNode item in Descendants(child))
			{
				yield return item;
			}
		}
	}

	private static bool IsBeautifiableText(string? text, int minSolid = 2)
	{
		if (string.IsNullOrEmpty(text))
		{
			return false;
		}
		int num = 0;
		foreach (char c in text)
		{
			if (char.IsWhiteSpace(c))
			{
				continue;
			}
			if (!IsTextChar(c))
			{
				return false;
			}
			if (IsSolidChar(c))
			{
				num++;
			}
		}
		return num >= minSolid;
	}

	private static bool IsTextChar(char ch)
	{
		if (IsHanChar(ch))
		{
			return true;
		}
		if (ch >= '0' && ch <= '9')
		{
			return true;
		}
		if (ch >= '０' && ch <= '９')
		{
			return true;
		}
		if (ch >= '①' && ch <= '⒇')
		{
			return true;
		}
		// 0.9.128：拉丁字母进美化文本。物理笔记里 v/m/F/q/I/U 是刚需，以前这里
		// 不认字母，含字母的一段话会被整段判成「不是文字」而保持手写，或者被
		// RescueSingleChars「救」成汉字/数字。
		if (CharRecognizer.IsLatinLetter(ch))
		{
			return true;
		}
		switch (ch)
		{
		case '(':
		case ')':
		case '.':
		case '（':
		case '）':
		case '．':
			return true;
		default:
			return false;
		}
	}

	/// <summary>算「实字」的字符：汉字、数字、圈码、拉丁字母。行高/笔画数/字号
	/// 等一整套判据都拿它当分母，漏了哪一类，整段就会被判成“没字”。</summary>
	private static bool IsSolidChar(char ch)
	{
		if (ch >= '一' && ch <= '鿿')
		{
			return true;
		}
		if (ch >= '0' && ch <= '9')
		{
			return true;
		}
		if (ch >= '０' && ch <= '９')
		{
			return true;
		}
		if (ch >= '①' && ch <= '⒇')
		{
			return true;
		}
		return CharRecognizer.IsLatinLetter(ch);
	}

	private static bool IsHanChar(char ch)
	{
		if (ch >= '一' && ch <= '鿿')
		{
			return true;
		}
		if (ch >= '\u3000' && ch <= '〿')
		{
			return true;
		}
		switch (ch)
		{
		case '·':
		case '—':
		case '‘':
		case '’':
		case '“':
		case '”':
		case '…':
		case '、':
		case '。':
		case '《':
		case '》':
		case '【':
		case '】':
		case '！':
		case '（':
		case '）':
		case '，':
		case '：':
		case '；':
		case '？':
		case '～':
			return true;
		default:
			return false;
		}
	}

	private static bool IsDigitText(string? t)
	{
		if (t != null && t.Length == 1)
		{
			char c = t[0];
			if (c >= '0')
			{
				return c <= '9';
			}
			return false;
		}
		return false;
	}

	private static bool IsSeqPunctText(string? t)
	{
		switch (t)
		{
		case ".":
		case "．":
		case "(":
		case ")":
		case "（":
		case "）":
			return true;
		default:
			return false;
		}
	}

	/// <summary>序号/顿号这类纯标点不参与字高统计：系统把「1、」「一、」切成单独的「、」词时，
	/// 它微小的字框会把最小字高拉到 8DIP 以下，让整段被 skip-short 误杀。
	/// 只用于字高统计，不能用于 SplitSegments 的成词拼接判据（那里仍是 IsSeqPunctText）。</summary>
	private static bool IsHeightExemptPunct(string? t)
	{
		if (IsSeqPunctText(t)) return true;
		return t == "、";
	}

	private static bool IsLightText(string? t)
	{
		if (!IsDigitText(t))
		{
			return IsSeqPunctText(t);
		}
		return true;
	}

	private static async Task<List<(Rect Box, char Ch, List<uint> Ids)>> ExtractRingsAsync(List<uint> lineIds, Dictionary<uint, InkStroke> byId, bool lineHasHan)
	{
		List<(Rect, char, List<uint>)> list = new List<(Rect, char, List<uint>)>();
		List<(uint Id, Rect Box, List<(float X, float Y)> Pts)> list2 = new();
		foreach (uint lineId in lineIds)
		{
			if (!byId.TryGetValue(lineId, out InkStroke value))
			{
				continue;
			}
			Rect boundingRect = value.BoundingRect;
			if (boundingRect.Width < 1.0 || boundingRect.Height < 1.0)
			{
				continue;
			}
			List<(float, float)> list3 = new List<(float, float)>();
			foreach (InkPoint inkPoint in value.GetInkPoints())
			{
				list3.Add(((float)inkPoint.Position.X, (float)inkPoint.Position.Y));
			}
			if (list3.Count >= 2)
			{
				list2.Add((lineId, boundingRect, list3));
			}
		}
		if (list2.Count == 0)
		{
			return list;
		}
		List<double> list4 = (from t in list2
			select t.Box.Height into v
			orderby v
			select v).ToList();
		double num = Math.Max(list4[list4.Count / 2], 8.0);
		list2.Sort(((uint Id, Rect Box, List<(float X, float Y)> Pts) a, (uint Id, Rect Box, List<(float X, float Y)> Pts) b) => a.Box.Left.CompareTo(b.Box.Left));
		List<List<(uint, Rect, List<(float, float)>)>> list5 = new List<List<(uint, Rect, List<(float, float)>)>>();
		List<(uint, Rect, List<(float, float)>)> list6 = new List<(uint, Rect, List<(float, float)>)>();
		double num2 = double.MinValue;
		foreach (var item2 in list2)
		{
			Rect item;
			if (list6.Count > 0)
			{
				item = item2.Item2;
				if (item.Left - num2 > 0.45 * num || list6.Count >= 8)
				{
					list5.Add(list6);
					list6 = new List<(uint, Rect, List<(float, float)>)>();
					num2 = double.MinValue;
				}
			}
			list6.Add(item2);
			double val = num2;
			item = item2.Item2;
			num2 = Math.Max(val, item.Right);
		}
		if (list6.Count > 0)
		{
			list5.Add(list6);
		}
		foreach (List<(uint, Rect, List<(float, float)>)> item3 in list5)
		{
			List<List<(float, float)>> list7 = new List<List<(float, float)>>(item3.Count);
			foreach (var item4 in item3)
			{
				list7.Add(item4.Item3);
			}
			bool flag = item3.Count == 1 && RingOneStroke(list7[0]);
			List<int> list8;
			if (!flag)
			{
				list8 = RingShaped(list7);
			}
			else
			{
				int num3 = 1;
				list8 = new List<int>(num3);
				CollectionsMarshal.SetCount(list8, num3);
				Span<int> span = CollectionsMarshal.AsSpan(list8);
				int index = 0;
				span[index] = 0;
			}
			List<int> list9 = list8;
			if (list9.Count == 0 && !flag)
			{
				continue;
			}
			List<InkStroke> list10 = new List<InkStroke>(item3.Count);
			foreach (var item5 in item3)
			{
				if (byId.TryGetValue(item5.Item1, out InkStroke value2))
				{
					list10.Add(value2);
				}
			}
			if (list10.Count == 0)
			{
				continue;
			}
			string text = "";
			if (!flag)
			{
				List<InkStroke> list11 = new List<InkStroke>(list10.Count);
				for (int num4 = 0; num4 < list10.Count; num4++)
				{
					if (!list9.Contains(num4))
					{
						list11.Add(list10[num4]);
					}
				}
				if (list11.Count == 0)
				{
					continue;
				}
				IReadOnlyList<(string, double)> readOnlyList = await StrokeRecognizer.RecognizeAsync(list11, 3);
				if (readOnlyList.Count == 0)
				{
					continue;
				}
				text = readOnlyList[0].Item1;
				if (text.Length != 1)
				{
					continue;
				}
				char c = text[0];
				bool num5 = c >= '0' && c <= '9';
				bool flag2;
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
					flag2 = true;
					break;
				default:
					flag2 = false;
					break;
				}
				bool flag3 = flag2;
				if (!num5 && flag3)
				{
					continue;
				}
			}
			double num6 = double.MaxValue;
			double num7 = double.MaxValue;
			double num8 = double.MinValue;
			double num9 = double.MinValue;
			foreach (var item6 in item3)
			{
				double val2 = num6;
				Rect item = item6.Item2;
				num6 = Math.Min(val2, item.Left);
				double val3 = num7;
				item = item6.Item2;
				num7 = Math.Min(val3, item.Top);
				double val4 = num8;
				item = item6.Item2;
				num8 = Math.Max(val4, item.Right);
				double val5 = num9;
				item = item6.Item2;
				num9 = Math.Max(val5, item.Bottom);
			}
			IReadOnlyList<(string, double)> readOnlyList2 = await StrokeRecognizer.RecognizeAsync(list10, 5, 20);
			if (readOnlyList2.Count == 0)
			{
				continue;
			}
			(string, double) tuple = readOnlyList2[0];
			if (tuple.Item1.Length != 1 || !CharRecognizer.IsCircledNumber(tuple.Item1[0]))
			{
				continue;
			}
			double num10 = (lineHasHan ? 0.4 : 0.7) + (flag ? 0.1 : 0.0);
			if (!(tuple.Item2 < num10) && (readOnlyList2.Count <= 1 || !(readOnlyList2[1].Item2 > 0.0) || !(tuple.Item2 / readOnlyList2[1].Item2 < 1.8)))
			{
				list.Add((new Rect(num6, num7, num8 - num6, num9 - num7), tuple.Item1[0], item3.Select<(uint, Rect, List<(float, float)>), uint>(((uint Id, Rect Box, List<(float X, float Y)> Pts) x) => x.Id).ToList()));
				RingLog($"ring-cand '{tuple.Item1}' p={tuple.Item2:F2} inner='{text}' n={list10.Count} at=({num6:F0},{num7:F0})");
			}
		}
		return list;
	}

	private static void RingLog(string msg)
	{
		InkProbe.Log(msg);
	}

	private static List<int> RingShaped(List<List<(float X, float Y)>> strokes)
	{
		if (strokes.Count < 2)
		{
			return new List<int>();
		}
		double num = double.MaxValue;
		double num2 = double.MaxValue;
		double num3 = double.MinValue;
		double num4 = double.MinValue;
		foreach (List<(float, float)> stroke in strokes)
		{
			foreach (var item in stroke)
			{
				num = Math.Min(num, item.Item1);
				num2 = Math.Min(num2, item.Item2);
				num3 = Math.Max(num3, item.Item1);
				num4 = Math.Max(num4, item.Item2);
			}
		}
		double num5 = Math.Max((num3 - num) * (num4 - num2), 1E-06);
		List<(double, double, double, double, double, double, double, double, double)> list = new List<(double, double, double, double, double, double, double, double, double)>(strokes.Count);
		foreach (List<(float, float)> stroke2 in strokes)
		{
			double num6 = double.MaxValue;
			double num7 = double.MaxValue;
			double num8 = double.MinValue;
			double num9 = double.MinValue;
			double num10 = 0.0;
			for (int i = 0; i < stroke2.Count; i++)
			{
				num6 = Math.Min(num6, stroke2[i].Item1);
				num8 = Math.Max(num8, stroke2[i].Item1);
				num7 = Math.Min(num7, stroke2[i].Item2);
				num9 = Math.Max(num9, stroke2[i].Item2);
				if (i > 0)
				{
					float num11 = stroke2[i].Item1 - stroke2[i - 1].Item1;
					float num12 = stroke2[i].Item2 - stroke2[i - 1].Item2;
					num10 += Math.Sqrt(num11 * num11 + num12 * num12);
				}
			}
			double num13 = Math.Max(num8 - num6, 1E-06);
			double num14 = Math.Max(num9 - num7, 1E-06);
			double num15 = Math.Max(Math.Sqrt(num13 * num13 + num14 * num14), 1E-06);
			float num16 = stroke2[stroke2.Count - 1].Item1 - stroke2[0].Item1;
			float num17 = stroke2[stroke2.Count - 1].Item2 - stroke2[0].Item2;
			double num18 = Math.Sqrt(num16 * num16 + num17 * num17);
			list.Add((num13 * num14 / num5, num18 / num15, num10 / num15, (num6 + num8) / 2.0, (num7 + num9) / 2.0, num6, num8, num7, num9));
		}
		int num19 = -1;
		double num20 = 0.0;
		for (int j = 0; j < list.Count; j++)
		{
			(double, double, double, double, double, double, double, double, double) tuple = list[j];
			if (tuple.Item1 > 0.4 && tuple.Item2 < 0.68 && tuple.Item3 > 1.9 && tuple.Item1 > num20)
			{
				num19 = j;
				(num20, _, _, _, _, _, _, _, _) = tuple;
			}
		}
		if (num19 < 0)
		{
			return new List<int>();
		}
		(double, double, double, double, double, double, double, double, double) tuple3 = list[num19];
		for (int k = 0; k < list.Count; k++)
		{
			if (k != num19 && list[k].Item4 >= tuple3.Item6 - 6.0 && list[k].Item4 <= tuple3.Item7 + 6.0 && list[k].Item5 >= tuple3.Rest.Item1 - 6.0 && list[k].Item5 <= tuple3.Rest.Item2 + 6.0)
			{
				int num21 = 1;
				List<int> list2 = new List<int>(num21);
				CollectionsMarshal.SetCount(list2, num21);
				Span<int> span = CollectionsMarshal.AsSpan(list2);
				int index = 0;
				span[index] = num19;
				return list2;
			}
		}
		return new List<int>();
	}

	private static bool RingOneStroke(List<(float X, float Y)> q)
	{
		if (q.Count < 3)
		{
			return false;
		}
		double num = double.MaxValue;
		double num2 = double.MaxValue;
		double num3 = double.MinValue;
		double num4 = double.MinValue;
		double num5 = 0.0;
		for (int i = 0; i < q.Count; i++)
		{
			num = Math.Min(num, q[i].X);
			num3 = Math.Max(num3, q[i].X);
			num2 = Math.Min(num2, q[i].Y);
			num4 = Math.Max(num4, q[i].Y);
			if (i > 0)
			{
				float num6 = q[i].X - q[i - 1].X;
				float num7 = q[i].Y - q[i - 1].Y;
				num5 += Math.Sqrt(num6 * num6 + num7 * num7);
			}
		}
		double num8 = Math.Max(num3 - num, 1E-06);
		double num9 = Math.Max(num4 - num2, 1E-06);
		double num10 = Math.Max(Math.Sqrt(num8 * num8 + num9 * num9), 1E-06);
		if (num8 / num9 < 0.45 || num8 / num9 > 2.2)
		{
			return false;
		}
		return num5 / num10 >= 2.9;
	}

	private static async Task<string?> ShortPreferredText(string text, List<InkAnalysisInkWord> segWords, List<uint> segIds, Dictionary<uint, InkStroke> byId)
	{
		if (text.Length != 1)
		{
			return null;
		}
		char c = text[0];
		bool flag = c >= '一' && c <= '鿿';
		bool beautifySingle = AppSettings.BeautifySingle;
		if (!beautifySingle && !flag && !char.IsDigit(c) && !CharRecognizer.IsCircledNumber(c))
		{
			return null;
		}
		if (segWords.Count != 1)
		{
			return null;
		}
		Rect boundingRect = segWords[0].BoundingRect;
		if (boundingRect.Width < MinDip(10.0) || boundingRect.Height < MinDip(6.0))
		{
			return null;
		}
		double num = ((boundingRect.Height > 0.5) ? (boundingRect.Width / boundingRect.Height) : 0.0);
		if (!beautifySingle && (num < 0.34 || num > 3.0))
		{
			return null;
		}
		List<InkStroke> list = new List<InkStroke>(segIds.Count);
		foreach (uint segId in segIds)
		{
			if (byId.TryGetValue(segId, out InkStroke value))
			{
				list.Add(value);
			}
		}
		if (list.Count == 0)
		{
			return null;
		}
		if (!beautifySingle && flag && list.Count < 2)
		{
			return null;
		}
		if (list.Count > 16)
		{
			return null;
		}
		IReadOnlyList<(string, double)> readOnlyList = await CharRecognizer.RecognizeScoredAsync(list, char.IsDigit(c));
		if (readOnlyList.Count == 0)
		{
			return null;
		}
		string text2 = CharRecognizer.PickFrom(readOnlyList.Select<(string, double), string>(((string Char, double Prob) tuple) => tuple.Char).ToList(), IsOddHanChar, c, CharRecognizer.IsCircledNumber(c));
		if (text2 == null)
		{
			return null;
		}
		if (CharRecognizer.SameAs(text2, c))
		{
			return text2;
		}
		double num2 = CharRecognizer.ProbOf(readOnlyList, text2);
		double num3 = ConfGate(readOnlyList, text2);
		if (AppSettings.BeautifySingle && num2 >= num3 && (!CharRecognizer.IsCircledNumber(c) || CharRecognizer.IsCircledNumber(text2[0])))
		{
			InkProbe.Log($"single-conf '{c}' -> '{text2}' p={num2:F2} gate={num3:F2}");
			return text2;
		}
		if (AppSettings.BeautifySingle && num2 < num3)
		{
			InkProbe.Log($"single-lowconf '{c}' -> '{text2}' p={num2:F2} gate={num3:F2} 保持手写");
		}
		if (char.IsDigit(c) || CharRecognizer.IsCircledNumber(c))
		{
			char c2 = text2[0];
			if ((c2 >= '0' && c2 <= '9') || CharRecognizer.IsCircledNumber(text2[0]))
			{
				return text2;
			}
		}
		return null;
	}

	private static bool SameChar(string? got, char want)
	{
		if (got == null || got.Length != 1)
		{
			return false;
		}
		char c = got[0];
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

	private static async Task<bool> DoubleCheckedShort(string text, List<uint> segIds, Dictionary<uint, InkStroke> byId)
	{
		// 0.9.128：字母也算实字，否则单个字母永远拿不到「双引擎确认」这条路，
		// 落到 minHan 判据上直接被当成太短的噪声。
		List<char> list = text.Where(IsSolidChar).ToList();
		if (list.Count != 1)
		{
			return false;
		}
		char c = list[0];
		List<InkStroke> list2 = new List<InkStroke>();
		foreach (uint segId in segIds)
		{
			if (byId.TryGetValue(segId, out InkStroke value))
			{
				list2.Add(value);
			}
		}
		if (list2.Count == 0)
		{
			return false;
		}
		foreach (string item in await CharRecognizer.RecognizeCharAsync(list2))
		{
			if (item.Length == 1)
			{
				char c2 = item[0];
				if (c2 == c || (char.IsDigit(c2) && char.IsDigit(c) && (int)char.GetNumericValue(c2) == (int)char.GetNumericValue(c)))
				{
					return true;
				}
			}
		}
		return false;
	}

	private static IReadOnlyList<string> SafeAlternates(InkAnalysisInkWord w)
	{
		try
		{
			IReadOnlyList<string> textAlternates = w.TextAlternates;
			return textAlternates ?? Array.Empty<string>();
		}
		catch
		{
			return Array.Empty<string>();
		}
	}

	private static HashSet<InkAnalysisInkWord> MarkUntrusted(List<InkAnalysisInkWord> words, Rect rect, Dictionary<uint, InkStroke> byId, Action<string>? note, bool selectedByUser = false)
	{
		HashSet<InkAnalysisInkWord> hashSet = new HashSet<InkAnalysisInkWord>();
		double medH = MedianHeight(words);
		int num = 0;
		foreach (InkAnalysisInkWord word in words)
		{
			string text = word.RecognizedText ?? "";
			int n = word.GetStrokeIds()?.Count ?? 0;
			Rect boundingRect = word.BoundingRect;
			double ar = ((boundingRect.Height > 0.5) ? (boundingRect.Width / boundingRect.Height) : 0.0);
			string text2 = null;
			string why3;
			if (LooksLikeLoop(word, byId, out bool _, out string why))
			{
				text2 = "loop " + why;
			}
			else if (!IsWordJoinable(word))
			{
				text2 = "not-text";
			}
			else if (IsDigitText(text))
			{
				if (!IsDigitTrustworthy(word, medH, boundingRect, n, ar, out string why2))
				{
					// 1.8.11：手动套索时，系统那套「笔画数/细高比/备选表」判据不再一票否决；
					// 几何 + 单字识别器候选「严格同族」确认是数字的，放行进 TryEmit 的数字几何路径。
					if (!(selectedByUser && GeometryConfirmsDigit(word, byId)))
					{
						text2 = why2;
					}
				}
			}
			else if (text.Any((char ch) => ch >= '一' && ch <= '鿿') && IsSuspiciousHan(word, boundingRect, n, ar, out why3))
			{
				text2 = why3;
			}
			if (text2 != null)
			{
				hashSet.Add(word);
				if (num++ < 10)
				{
					note?.Invoke("untrusted '" + text + "' " + text2);
				}
			}
		}
		RescueSingleChars(hashSet, byId, note);
		return hashSet;
	}

	private static void RescueSingleChars(HashSet<InkAnalysisInkWord> bad, Dictionary<uint, InkStroke> byId, Action<string>? note)
	{
		// 可靠模式：不拿另一个未校准单字模型的 top-1 去给不可信片段“翻案”。
		if (AppSettings.BeautifySafeMode)
		{
			return;
		}
		if (bad.Count == 0)
		{
			return;
		}
		InkAnalysisInkWord[] array = bad.ToArray();
		foreach (InkAnalysisInkWord inkAnalysisInkWord in array)
		{
			string text = inkAnalysisInkWord.RecognizedText ?? "";
			if (text.Length != 1)
			{
				continue;
			}
			char c = text[0];
			bool beautifySingle = AppSettings.BeautifySingle;
			if (!beautifySingle && ((!IsHanChar(c) && !char.IsDigit(c)) || IsOddHanChar(c)))
			{
				continue;
			}
			Rect boundingRect = inkAnalysisInkWord.BoundingRect;
			if (boundingRect.Width < 6.0 || boundingRect.Height < 4.0 || (!beautifySingle && LooksLikeLoop(inkAnalysisInkWord, byId, out bool _, out string _)))
			{
				continue;
			}
			IReadOnlyList<uint> strokeIds = inkAnalysisInkWord.GetStrokeIds();
			if (strokeIds == null || strokeIds.Count == 0 || strokeIds.Count > 24)
			{
				continue;
			}
			List<InkStroke> list = new List<InkStroke>(strokeIds.Count);
			foreach (uint item in strokeIds)
			{
				if (byId.TryGetValue(item, out InkStroke value))
				{
					list.Add(value);
				}
			}
			if (list.Count != 0)
			{
				string text2 = CharRecognizer.PreferText(list, IsOddHanChar);
				if (text2 != null && (beautifySingle || SameChar(text2, c)))
				{
					bad.Remove(inkAnalysisInkWord);
					note?.Invoke(beautifySingle ? $"rescue-single '{c}' -> '{text2}' (识别器首选)" : $"rescue-single '{c}' (双引擎一致)");
				}
			}
		}
	}

	/// <summary>
	/// 1.8.11：手动套索时给「系统认成数字、但被 IsDigitTrustworthy 判为不可信」的单词一次复核：
	/// 几何判它像数字，且单字识别器的候选表里真有同族的数字（几何定族 + 候选定字，严格同族）。
	/// 两条同时成立才放行——纯几何不算数（「十」像 4、「口」像 0，必须靠候选表挡住）。
	/// </summary>
	private static bool GeometryConfirmsDigit(InkAnalysisInkWord word, Dictionary<uint, InkStroke> byId)
	{
		IReadOnlyList<uint> strokeIds = word.GetStrokeIds();
		if (strokeIds == null || strokeIds.Count == 0 || strokeIds.Count > 4) return false;
		List<InkStroke> strokes = new List<InkStroke>(strokeIds.Count);
		foreach (uint id in strokeIds)
		{
			if (!byId.TryGetValue(id, out InkStroke s)) return false;
			strokes.Add(s);
		}
		IReadOnlyList<(string Char, double Prob)> scored = CharRecognizer.RecognizeScored(strokes);
		if (scored.Count == 0) return false;
		List<string> cands = scored.Select<(string Char, double Prob), string>(((string Char, double Prob) c) => c.Char).ToList();
		return DigitGeometry.Recognize(strokes, cands, out _, loose: false).HasValue;
	}

	private static bool IsDigitTrustworthy(InkAnalysisInkWord w, double medH, Rect r, int n, double ar, out string why)
	{
		why = "";
		if ((n < 1 || n > 3) ? true : false)
		{
			why = $"digit-strokes={n}";
			return false;
		}
		if (r.Width < 2.0 || r.Height < 3.0)
		{
			why = $"digit-tiny {r.Width:F0}x{r.Height:F0}";
			return false;
		}
		if (medH > 0.0 && r.Height < medH * 0.42)
		{
			why = $"digit-low h={r.Height:F0}/{medH:F0}";
			return false;
		}
		if (ar > 2.0 || ar < 0.12)
		{
			why = $"digit-ar={ar:F2}";
			return false;
		}
		int num = 0;
		foreach (string item in SafeAlternates(w).Take(5))
		{
			if (item != null && item.Length == 1)
			{
				char c = item[0];
				if (c >= '0' && c <= '9')
				{
					num++;
				}
			}
		}
		if (num < 1)
		{
			why = "digit-no-alt";
			return false;
		}
		return true;
	}

	private static bool IsSuspiciousHan(InkAnalysisInkWord w, Rect r, int n, double ar, out string why)
	{
		why = "";
		string text = w.RecognizedText ?? "";
		if (ar > 1.9 && n >= 4)
		{
			why = $"merged ar={ar:F2} n={n}";
			return true;
		}
		if (ar > 3.2 && n <= 3)
		{
			why = $"flat-line ar={ar:F2} n={n}";
			return true;
		}
		string text2 = text;
		foreach (char c in text2)
		{
			if (IsOddHanChar(c))
			{
				why = $"odd-glyph '{c}' U+{c:X4}";
				return true;
			}
		}
		if (n <= 1 && !SingleStrokeOk(text))
		{
			why = "one-stroke '" + text + "'";
			return true;
		}
		IReadOnlyList<string> source = SafeAlternates(w);
		int num = 0;
		foreach (string item in source.Take(6))
		{
			if (item != null && item.Length == 1 && !IsHanChar(item[0]) && !IsTextChar(item[0]))
			{
				num++;
			}
		}
		if (num >= 2)
		{
			why = $"low-conf nonHan={num}";
			return true;
		}
		return false;
	}

	private static bool LooksLikeWord(IReadOnlyList<(string Char, double Prob)> scored, string? agreeWith = null)
	{
		if (agreeWith != null && agreeWith.Length == 1)
		{
			char c = agreeWith[0];
			if ((c >= '一' && c <= '鿿') || CharRecognizer.IsCircledNumber(c))
			{
				for (int i = 0; i < scored.Count && i < 5; i++)
				{
					if (CharRecognizer.SameAs(scored[i].Char, c))
					{
						return true;
					}
				}
			}
		}
		for (int j = 0; j < scored.Count && j < 3; j++)
		{
			var (text, num) = scored[j];
			if (text.Length == 1)
			{
				char c2 = text[0];
				bool flag = ((c2 < '一' || c2 > '鿿') ? true : false);
				if ((!flag || CharRecognizer.IsCircledNumber(c2)) && num >= 0.45)
				{
					return true;
				}
			}
		}
		return false;
	}

	private static double ConfGate(IReadOnlyList<(string Char, double Prob)> scored, string picked)
	{
		int num = -1;
		for (int i = 0; i < scored.Count; i++)
		{
			if (scored[i].Char == picked)
			{
				num = i;
				break;
			}
		}
		if (num < 0)
		{
			return 1.0;
		}
		for (int j = 0; j < num; j++)
		{
			string item = scored[j].Char;
			if (item.Length == 1 && CharRecognizer.IsUsableChar(item[0]))
			{
				return 0.6;
			}
		}
		return 0.25;
	}

	private static bool IsOddHanChar(char ch)
	{
		if (ch < '一')
		{
			return false;
		}
		if (ch >= '龦' && ch <= '鿿')
		{
			return true;
		}
		if (ch >= '㐀' && ch <= '䶿')
		{
			return true;
		}
		if (ch >= '豈' && ch <= '\ufaff')
		{
			return true;
		}
		if (ch > '\uffff')
		{
			return true;
		}
		if (ch <= '鿿' && !InGb2312(ch))
		{
			return true;
		}
		return "艹灬巛冫乂厶亠囗忄丶丿亅乀冖宀罒癶匚卩彳亻讠氵扌犭纟辶攵殳爿疒虍覀巜巿弋厷".Contains(ch);
	}

	private static bool InGb2312(char ch)
	{
		using (_gb2312Gate.EnterScope())
		{
			if (_gb2312Yes.Contains(ch))
			{
				return true;
			}
			if (_gb2312No.Contains(ch))
			{
				return false;
			}
			try
			{
				Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
				bool num = Encoding.GetEncoding("GB2312").GetBytes(ch.ToString()).Length == 2;
				(num ? _gb2312Yes : _gb2312No).Add(ch);
				return num;
			}
			catch
			{
				return true;
			}
		}
	}

	private static bool SingleStrokeOk(string t)
	{
		if (t != null)
		{
			int length = t.Length;
			if (length == 1)
			{
				switch (t[0])
				{
				case '〇':
				case '一':
				case '丨':
				case '丶':
				case '丿':
				case '乀':
				case '乙':
				case '亅':
				case '口':
					return true;
				}
			}
		}
		return false;
	}

	private static string NormalizeText(string text)
	{
		if (text.Length == 0)
		{
			return text;
		}
		StringBuilder stringBuilder = new StringBuilder(text.Length);
		foreach (char c in text)
		{
			switch (c)
			{
			case '０':
			case '１':
			case '２':
			case '３':
			case '４':
			case '５':
			case '６':
			case '７':
			case '８':
			case '９':
				stringBuilder.Append((char)(c - 65296 + 48));
				break;
			default:
				stringBuilder.Append(c);
				break;
			case ' ':
				break;
			}
		}
		return stringBuilder.ToString();
	}

	/// <summary>
	/// 按 RenderTexts 完全相同的字体、字号、行高设置量一次 DesiredSize.Width。
	/// WinUI 字体回退/比例字距/kerning 都由同一套排版器处理，估计算法不再参与最终定位。
	/// 返回 0 表示当前线程不能建立文本度量，由调用方退回保守估算。
	/// </summary>
	internal static double MeasureTextWidth(string text, string family, double fontSize)
	{
		try
		{
			var probe = new TextBlock
			{
				Text = text,
				FontFamily = new Microsoft.UI.Xaml.Media.FontFamily(BeautifyFonts.XamlFamily(family)),
				FontSize = fontSize,
				LineHeight = fontSize,
				LineStackingStrategy = Microsoft.UI.Xaml.LineStackingStrategy.BlockLineHeight,
				TextWrapping = Microsoft.UI.Xaml.TextWrapping.NoWrap
			};
			probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
			double width = probe.DesiredSize.Width;
			return double.IsFinite(width) && width > 0.0 ? width : 0.0;
		}
		catch
		{
			return 0.0;
		}
	}

	private static uint DominantArgb(List<InkStroke> strokes)
	{
		Dictionary<uint, int> dictionary = new Dictionary<uint, int>();
		foreach (InkStroke stroke in strokes)
		{
			Color color = stroke.DrawingAttributes.Color;
			uint key = InkTheme.ToArgb(InkTheme.Canonical(Color.FromArgb(color.A, color.R, color.G, color.B)));
			dictionary[key] = ((!dictionary.TryGetValue(key, out var value)) ? 1 : (value + 1));
		}
		uint result = 4280163095u;
		int num = 0;
		foreach (var (num4, num5) in dictionary)
		{
			if (num5 > num)
			{
				result = num4;
				num = num5;
			}
		}
		return result;
	}
}
