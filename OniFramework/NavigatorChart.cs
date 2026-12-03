using System;
using System.Collections.Generic;
using System.Globalization;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace OniFramework
{
	/// <summary>
	/// The Navigator's one chart widget (every chart is a data adapter onto it). A <c>MaskableGraphic</c> that draws its own mesh: the plot background,
	/// grid, axes, polylines, vertical and horizontal guides, dots and the cursor crosshair, all as
	/// quads, the way Stationeers' Stationpedia draws its phase diagram with a UI line renderer
	/// (<c>UI.PhaseChange.PhaseChangeDiagram</c>); ONI ships none, so this is that renderer. Tick
	/// labels, the readout and placed labels are <c>LocText</c> children from
	/// <see cref="NavigatorWidgets.Text"/>. Masked by the card's scroll viewport like any graphic.
	///
	/// Data coordinates throughout: an adapter sets the axis ranges, adds lines, guides, dots and
	/// labels in its own units, and gives the cursor two functions, <see cref="Ride"/> (data X to
	/// the point the cursor sits on, the Stationpedia cursor that rides the curve by X alone) and
	/// <see cref="Readout"/> (that point as text). <see cref="LogY"/> maps Y through log10.
	///
	/// The cursor follows real pointer events (<see cref="OnPointerMove"/>, which a rig can send
	/// through <c>ExecuteEvents</c>) and, while the pointer is over the chart, the live mouse
	/// position whenever it moves, so it works whether or not the input module sends move events.
	/// Read-only: nothing here touches the simulation.
	/// </summary>
	internal sealed class NavigatorChart : MaskableGraphic, IPointerMoveHandler, IPointerEnterHandler, IPointerExitHandler
	{
		internal sealed class Line
		{
			internal readonly List<Vector2> Points = new List<Vector2>();
			internal Color Colour;
			internal float Width = 2f;
			internal bool Dashed;
		}

		internal struct Dot
		{
			internal Vector2 At;
			internal Color Colour;
			internal float Size;
		}

		private struct Placed
		{
			internal Vector2 At;
			internal string Text;
			internal Color Colour;
			internal TextAlignmentOptions Align;
		}

		// Plot margins inside the chart rect: tick labels left and below, readout above.
		private const float Left = 46f, Right = 8f, Top = 20f, Bottom = 30f;
		private const float TickSize = 10f;

		internal static readonly Color GridColour = new Color(1f, 1f, 1f, 0.06f);
		internal static readonly Color AxisColour = NavigatorWidgets.Hex("#59606b");
		internal static readonly Color CrosshairColour = new Color(1f, 1f, 1f, 0.35f);
		private static readonly Color PlotColour = NavigatorWidgets.Hex("#14161a");

		internal float XMin, XMax = 1f, YMin, YMax = 1f;
		internal bool LogY;
		internal string XTitle = "", YTitle = "";
		internal Func<float, string> XTick = v => v.ToString("0.##", CultureInfo.InvariantCulture);
		internal Func<float, string> YTick = v => v.ToString("0.##", CultureInfo.InvariantCulture);

		/// <summary>Data X to the point the cursor sits on; null where there is none.</summary>
		internal Func<float, Vector2?> Ride;

		/// <summary>The cursor's point as the readout's text.</summary>
		internal Func<Vector2, string> Readout;

		internal readonly List<Line> Lines = new List<Line>();
		internal readonly List<Dot> Dots = new List<Dot>();
		private readonly List<Placed> placed = new List<Placed>();

		private readonly List<LocText> labels = new List<LocText>();
		private LocText readout;
		private bool hovering;
		private bool labelsDirty;
		private Camera hoverCamera;
		private Vector2 lastMouse = new Vector2(float.NaN, float.NaN);

		/// <summary>The cursor's point in data units, or null when the cursor is not on the chart.</summary>
		internal Vector2? CursorPoint { get; private set; }

		/// <summary>The readout's current text (the rig reads it).</summary>
		internal string ReadoutText => readout != null ? readout.text : "";

		internal static NavigatorChart Create(Transform parent, string name, float height)
		{
			var go = new GameObject(name, typeof(RectTransform));
			go.transform.SetParent(parent, false);
			var chart = go.AddComponent<NavigatorChart>();
			chart.color = Color.white;
			chart.raycastTarget = true;
			var le = go.AddComponent<LayoutElement>();
			le.minHeight = le.preferredHeight = height;
			le.flexibleWidth = 1f;
			return chart;
		}

		/// <summary>A line in data units, drawn in order of adding.</summary>
		internal Line AddLine(Color colour, float width = 2f, bool dashed = false)
		{
			var line = new Line { Colour = colour, Width = width, Dashed = dashed };
			Lines.Add(line);
			return line;
		}

		/// <summary>A vertical guide at data X from <paramref name="y0"/> to <paramref name="y1"/> (data Y).</summary>
		internal Line Vertical(float x, float y0, float y1, Color colour, float width = 2f, bool dashed = false)
		{
			var line = AddLine(colour, width, dashed);
			line.Points.Add(new Vector2(x, y0));
			line.Points.Add(new Vector2(x, y1));
			return line;
		}

		/// <summary>A horizontal guide across the plot at data Y.</summary>
		internal Line Horizontal(float y, Color colour, float width = 1.5f, bool dashed = true)
		{
			var line = AddLine(colour, width, dashed);
			line.Points.Add(new Vector2(XMin, y));
			line.Points.Add(new Vector2(XMax, y));
			return line;
		}

		internal void AddDot(Vector2 at, Color colour, float size = 7f) => Dots.Add(new Dot { At = at, Colour = colour, Size = size });

		/// <summary>A text placed at a data point (clamped into the plot), e.g. a region or a guide's name.</summary>
		internal void Label(Vector2 at, string text, Color colour, TextAlignmentOptions align = TextAlignmentOptions.Center) =>
			placed.Add(new Placed { At = at, Text = text, Colour = colour, Align = align });

		/// <summary>Drops every line, dot and label, keeping the axes; the adapter then adds again and calls <see cref="Redraw"/>.</summary>
		internal void ClearContent()
		{
			Lines.Clear();
			Dots.Clear();
			placed.Clear();
			CursorPoint = null;
		}

		/// <summary>Rebuilds the tick labels and placed labels and marks the mesh dirty.</summary>
		internal void Redraw()
		{
			foreach (LocText l in labels)
			{
				l.gameObject.SetActive(false);
				Destroy(l.gameObject);
			}
			labels.Clear();
			if (readout == null)
			{
				readout = NavigatorWidgets.Text(transform, "Readout", "", 11f, FontStyles.Normal, TextAlignmentOptions.Right);
				readout.rectTransform.anchorMin = new Vector2(0f, 1f);
				readout.rectTransform.anchorMax = new Vector2(1f, 1f);
				readout.rectTransform.pivot = new Vector2(1f, 1f);
				readout.rectTransform.offsetMin = new Vector2(Left + 60f, -Top + 2f);
				readout.rectTransform.offsetMax = new Vector2(-Right, 0f);
			}
			UpdateReadout();
			Rect plot = PlotRect;
			if (plot.width <= 0f || plot.height <= 0f)
			{
				SetVerticesDirty();
				return;
			}
			var unit = MakeLabel(YTitle, new Rect(0f, plot.yMax + 2f, Left + 60f, Top - 2f), TextAlignmentOptions.Left, NavigatorWidgets.DimTextColour);
			unit.name = "YTitle";
			var xTitle = MakeLabel(XTitle, new Rect(plot.xMin, 0f, plot.width, 14f), TextAlignmentOptions.Center, NavigatorWidgets.DimTextColour);
			xTitle.name = "XTitle";
			foreach (float v in YTicks())
			{
				float y = MapY(v);
				MakeLabel(YTick(v), new Rect(0f, y - 7f, Left - 4f, 14f), TextAlignmentOptions.Right, NavigatorWidgets.DimTextColour).name = "YTick";
			}
			float[] xs = XTicks();
			float slot = xs.Length > 1 ? Mathf.Abs(MapX(xs[1]) - MapX(xs[0])) : plot.width;
			foreach (float v in xs)
			{
				float x = MapX(v);
				MakeLabel(XTick(v), new Rect(x - slot / 2f, 14f, slot, 14f), TextAlignmentOptions.Center, NavigatorWidgets.DimTextColour).name = "XTick";
			}
			foreach (Placed p in placed)
			{
				Vector2 at = DataToLocal(p.At);
				float w = 12f + 6.5f * p.Text.Length;
				float x = p.Align == TextAlignmentOptions.Left ? at.x : p.Align == TextAlignmentOptions.Right ? at.x - w : at.x - w / 2f;
				x = Mathf.Clamp(x, plot.xMin + 1f, plot.xMax - w - 1f);
				float y = Mathf.Clamp(at.y - 7f, plot.yMin + 1f, plot.yMax - 15f);
				MakeLabel(p.Text, new Rect(x, y, w, 14f), p.Align, p.Colour).name = "Placed";
			}
			SetVerticesDirty();
		}

		// A label in chart-local coordinates measured from the bottom-left corner.
		private LocText MakeLabel(string text, Rect r, TextAlignmentOptions align, Color colour)
		{
			var label = NavigatorWidgets.Text(transform, "Label", text, TickSize, FontStyles.Normal, align);
			label.color = colour;
			var rt = label.rectTransform;
			rt.anchorMin = rt.anchorMax = rt.pivot = Vector2.zero;
			rt.anchoredPosition = new Vector2(r.x, r.y);
			rt.sizeDelta = new Vector2(r.width, r.height);
			labels.Add(label);
			return label;
		}

		protected override void OnRectTransformDimensionsChange()
		{
			base.OnRectTransformDimensionsChange();
			// The layout sizes the chart after it is built: place the labels against the final rect,
			// next frame, outside the canvas rebuild that reported the change.
			labelsDirty = readout != null;
		}

		private void LateUpdate()
		{
			if (labelsDirty)
			{
				labelsDirty = false;
				Redraw();
			}
		}

		// ---- mapping -----------------------------------------------------------------------------

		/// <summary>The plot area in chart-local coordinates from the bottom-left corner.</summary>
		internal Rect PlotRect
		{
			get
			{
				Rect r = rectTransform.rect;
				return new Rect(Left, Bottom, r.width - Left - Right, r.height - Top - Bottom);
			}
		}

		private float Y(float v) => LogY ? Mathf.Log10(Mathf.Max(v, 1e-9f)) : v;

		private float MapX(float v)
		{
			Rect p = PlotRect;
			return p.xMin + (v - XMin) / (XMax - XMin) * p.width;
		}

		private float MapY(float v)
		{
			Rect p = PlotRect;
			float t = (Y(v) - Y(YMin)) / (Y(YMax) - Y(YMin));
			return p.yMin + t * p.height;
		}

		/// <summary>A data point in chart-local coordinates (bottom-left origin), unclamped.</summary>
		internal Vector2 DataToLocal(Vector2 d) => new Vector2(MapX(d.x), MapY(d.y));

		/// <summary>Chart-local X (bottom-left origin) to data X, clamped to the axis.</summary>
		internal float LocalToDataX(float x)
		{
			Rect p = PlotRect;
			return Mathf.Lerp(XMin, XMax, Mathf.Clamp01((x - p.xMin) / p.width));
		}

		// Local from bottom-left to the rect's pivot-relative space the mesh is built in.
		private Vector2 ToMesh(Vector2 local)
		{
			Rect r = rectTransform.rect;
			return new Vector2(r.xMin + local.x, r.yMin + local.y);
		}

		// ---- ticks -------------------------------------------------------------------------------

		private float[] XTicks() => LinearTicks(XMin, XMax, Mathf.Max(2, Mathf.FloorToInt(PlotRect.width / 52f)));

		private float[] YTicks()
		{
			if (!LogY)
			{
				return LinearTicks(YMin, YMax, Mathf.Max(2, Mathf.FloorToInt(PlotRect.height / 28f)));
			}
			var ticks = new List<float>();
			int lo = Mathf.CeilToInt(Mathf.Log10(YMin) - 1e-4f), hi = Mathf.FloorToInt(Mathf.Log10(YMax) + 1e-4f);
			int step = Mathf.Max(1, Mathf.CeilToInt((hi - lo + 1) / Mathf.Max(2f, PlotRect.height / 22f)));
			for (int e = lo; e <= hi; e += step)
			{
				ticks.Add(Mathf.Pow(10f, e));
			}
			return ticks.ToArray();
		}

		// "Nice" 1-2-5 ticks inside [min, max], at most about `count` of them.
		private static float[] LinearTicks(float min, float max, int count)
		{
			float span = max - min;
			if (span <= 0f)
			{
				return new[] { min };
			}
			float raw = span / count;
			float mag = Mathf.Pow(10f, Mathf.Floor(Mathf.Log10(raw)));
			float step = raw / mag < 1.5f ? mag : raw / mag < 3.5f ? 2f * mag : raw / mag < 7.5f ? 5f * mag : 10f * mag;
			var ticks = new List<float>();
			for (float v = Mathf.Ceil(min / step - 1e-4f) * step; v <= max + step * 1e-4f; v += step)
			{
				ticks.Add(Mathf.Abs(v) < step * 1e-4f ? 0f : v);
			}
			return ticks.ToArray();
		}

		// ---- mesh --------------------------------------------------------------------------------

		protected override void OnPopulateMesh(VertexHelper vh)
		{
			vh.Clear();
			Rect p = PlotRect;
			if (p.width <= 0f || p.height <= 0f || XMax <= XMin || Y(YMax) <= Y(YMin))
			{
				return;
			}
			Quad(vh, new Vector2(p.xMin, p.yMin), new Vector2(p.xMax, p.yMin), new Vector2(p.xMax, p.yMax), new Vector2(p.xMin, p.yMax), PlotColour);
			foreach (float v in YTicks())
			{
				Segment(vh, new Vector2(p.xMin, MapY(v)), new Vector2(p.xMax, MapY(v)), 1f, GridColour);
			}
			foreach (float v in XTicks())
			{
				Segment(vh, new Vector2(MapX(v), p.yMin), new Vector2(MapX(v), p.yMax), 1f, GridColour);
			}
			Segment(vh, new Vector2(p.xMin, p.yMin), new Vector2(p.xMax, p.yMin), 2f, AxisColour);
			Segment(vh, new Vector2(p.xMin, p.yMin), new Vector2(p.xMin, p.yMax), 2f, AxisColour);
			foreach (Line line in Lines)
			{
				for (int i = 1; i < line.Points.Count; i++)
				{
					Vector2 a = Clamp(DataToLocal(line.Points[i - 1])), b = Clamp(DataToLocal(line.Points[i]));
					if (line.Dashed)
					{
						Dashes(vh, a, b, line.Width, line.Colour);
					}
					else
					{
						Segment(vh, a, b, line.Width, line.Colour);
					}
				}
			}
			foreach (Dot dot in Dots)
			{
				Disc(vh, Clamp(DataToLocal(dot.At)), dot.Size / 2f, dot.Colour);
			}
			if (CursorPoint is Vector2 c)
			{
				Vector2 at = Clamp(DataToLocal(c));
				Segment(vh, new Vector2(at.x, p.yMin), new Vector2(at.x, p.yMax), 1f, CrosshairColour);
				Segment(vh, new Vector2(p.xMin, at.y), new Vector2(p.xMax, at.y), 1f, CrosshairColour);
				Disc(vh, at, 4f, Color.white);
			}
		}

		private Vector2 Clamp(Vector2 local)
		{
			Rect p = PlotRect;
			return new Vector2(Mathf.Clamp(local.x, p.xMin, p.xMax), Mathf.Clamp(local.y, p.yMin, p.yMax));
		}

		private void Segment(VertexHelper vh, Vector2 a, Vector2 b, float width, Color colour)
		{
			Vector2 d = b - a;
			if (d.sqrMagnitude < 1e-6f)
			{
				return;
			}
			Vector2 n = new Vector2(-d.y, d.x).normalized * (width / 2f);
			Quad(vh, a - n, b - n, b + n, a + n, colour);
		}

		private void Dashes(VertexHelper vh, Vector2 a, Vector2 b, float width, Color colour)
		{
			float length = Vector2.Distance(a, b);
			for (float s = 0f; s < length; s += 9f)
			{
				Segment(vh, Vector2.Lerp(a, b, s / length), Vector2.Lerp(a, b, Mathf.Min(s + 5f, length) / length), width, colour);
			}
		}

		private void Disc(VertexHelper vh, Vector2 at, float radius, Color colour)
		{
			int start = vh.currentVertCount;
			vh.AddVert(ToMesh(at), colour, Vector2.zero);
			const int sides = 12;
			for (int i = 0; i <= sides; i++)
			{
				float a = i * Mathf.PI * 2f / sides;
				vh.AddVert(ToMesh(at + new Vector2(Mathf.Cos(a), Mathf.Sin(a)) * radius), colour, Vector2.zero);
			}
			for (int i = 1; i <= sides; i++)
			{
				vh.AddTriangle(start, start + i, start + i + 1);
			}
		}

		private void Quad(VertexHelper vh, Vector2 a, Vector2 b, Vector2 c, Vector2 d, Color colour)
		{
			int start = vh.currentVertCount;
			vh.AddVert(ToMesh(a), colour, Vector2.zero);
			vh.AddVert(ToMesh(b), colour, Vector2.zero);
			vh.AddVert(ToMesh(c), colour, Vector2.zero);
			vh.AddVert(ToMesh(d), colour, Vector2.zero);
			vh.AddTriangle(start, start + 1, start + 2);
			vh.AddTriangle(start + 2, start + 3, start);
		}

		// ---- cursor ------------------------------------------------------------------------------

		public void OnPointerEnter(PointerEventData eventData)
		{
			hovering = true;
			hoverCamera = eventData.enterEventCamera;
		}

		public void OnPointerExit(PointerEventData eventData)
		{
			hovering = false;
			SetCursor(null);
		}

		public void OnPointerMove(PointerEventData eventData) => PointAt(eventData.position, eventData.enterEventCamera);

		private void Update()
		{
			if (!hovering)
			{
				return;
			}
			Vector2 mouse = KInputManager.GetMousePos();
			if (mouse != lastMouse)
			{
				lastMouse = mouse;
				PointAt(mouse, hoverCamera);
			}
		}

		/// <summary>Moves the cursor to a screen point, as a pointer over the chart does.</summary>
		internal void PointAt(Vector2 screen, Camera camera)
		{
			if (!RectTransformUtility.ScreenPointToLocalPointInRectangle(rectTransform, screen, camera, out Vector2 pivotLocal))
			{
				return;
			}
			Rect r = rectTransform.rect;
			Vector2 local = pivotLocal - new Vector2(r.xMin, r.yMin);
			Rect p = PlotRect;
			if (local.x < p.xMin || local.x > p.xMax || local.y < p.yMin || local.y > p.yMax)
			{
				SetCursor(null);
				return;
			}
			SetCursor(Ride != null ? Ride(LocalToDataX(local.x)) : null);
		}

		/// <summary>The screen point of a data X on the plot's middle line, for a rig to point at.</summary>
		internal Vector2 ScreenPointOf(float dataX, Camera camera)
		{
			Rect p = PlotRect;
			Vector2 local = ToMesh(new Vector2(MapX(dataX), p.center.y));
			return RectTransformUtility.WorldToScreenPoint(camera, rectTransform.TransformPoint(local));
		}

		private void SetCursor(Vector2? point)
		{
			CursorPoint = point;
			UpdateReadout();
			SetVerticesDirty();
		}

		private void UpdateReadout()
		{
			if (readout != null)
			{
				readout.text = CursorPoint is Vector2 c && Readout != null ? Readout(c) : "";
			}
		}

		/// <summary>
		/// Null when every label lies inside the chart and no two overlap by text width; else the
		/// first clash, named (the rig's layout check, as <see cref="NavigatorScreen.HeaderClash"/>).
		/// </summary>
		internal string LabelClash()
		{
			Rect r = rectTransform.rect;
			var boxes = new List<KeyValuePair<string, Rect>>();
			foreach (LocText l in labels)
			{
				if (string.IsNullOrEmpty(l.text))
				{
					continue;
				}
				RectTransform rt = l.rectTransform;
				float w = Mathf.Min(l.preferredWidth, rt.sizeDelta.x + 0.5f);
				if (l.preferredWidth > rt.sizeDelta.x + 0.5f)
				{
					return l.name + " '" + l.text + "' " + l.preferredWidth.ToString("F0") + " wider than its box " + rt.sizeDelta.x.ToString("F0");
				}
				float x = l.alignment == TextAlignmentOptions.Right ? rt.anchoredPosition.x + rt.sizeDelta.x - w
					: l.alignment == TextAlignmentOptions.Left ? rt.anchoredPosition.x
					: rt.anchoredPosition.x + (rt.sizeDelta.x - w) / 2f;
				var box = new Rect(x, rt.anchoredPosition.y, w, rt.sizeDelta.y);
				if (box.xMin < -0.5f || box.xMax > r.width + 0.5f || box.yMin < -0.5f || box.yMax > r.height + 0.5f)
				{
					return l.name + " '" + l.text + "' outside the chart";
				}
				boxes.Add(new KeyValuePair<string, Rect>(l.name + " '" + l.text + "'", box));
			}
			for (int i = 0; i < boxes.Count; i++)
			{
				for (int j = i + 1; j < boxes.Count; j++)
				{
					Rect a = boxes[i].Value, b = boxes[j].Value;
					// Touching edges are not a clash; a label's own height includes its leading.
					if (a.xMin < b.xMax - 1f && b.xMin < a.xMax - 1f && a.yMin < b.yMax - 3f && b.yMin < a.yMax - 3f)
					{
						return boxes[i].Key + " overlaps " + boxes[j].Key;
					}
				}
			}
			return null;
		}
	}
}
