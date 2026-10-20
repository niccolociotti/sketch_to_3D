using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using UnityEngine;
using UnityEngine.Rendering;

public static class SpatialSketchObj
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    public static string Export(List<Vector3[]> strokes)
    {
        var vertices = new StringBuilder();
        var lines = new StringBuilder();
        int count = 0;
        bool distinct = false;
        Vector3 first = default;
        foreach (var stroke in strokes)
        {
            if (stroke.Length < 2) continue;
            lines.Append("l");
            foreach (var point in stroke)
            {
                if (float.IsNaN(point.x) || float.IsInfinity(point.x) ||
                    float.IsNaN(point.y) || float.IsInfinity(point.y) ||
                    float.IsNaN(point.z) || float.IsInfinity(point.z)) throw new ArgumentException("Coordinate dello sketch non valide.");
                if (count == 0) first = point;
                else if ((point - first).sqrMagnitude > 1e-12f) distinct = true;
                if (++count > 100000) throw new ArgumentException("Lo sketch supera 100000 punti.");
                // Unity is left-handed; OBJ is right-handed. Import mirrors Z back.
                vertices.AppendFormat(Invariant, "v {0:R} {1:R} {2:R}\n", point.x, point.y, -point.z);
                lines.Append(' ').Append(count);
            }
            lines.Append('\n');
        }
        if (count < 2 || !distinct) throw new ArgumentException("Disegna almeno un tratto con due punti distinti.");
        string obj = vertices.Append(lines).ToString();
        if (Encoding.UTF8.GetByteCount(obj) > 8 * 1024 * 1024) throw new ArgumentException("Sketch superiore a 8 MiB.");
        return obj;
    }
    public static Mesh Import(string obj)
    {
        ReadGeometry(obj, out var vertices, out var triangles);
        var mesh = new Mesh { name = "NeuralSketchMesh", indexFormat = IndexFormat.UInt32 };
        mesh.SetVertices(vertices); mesh.SetTriangles(triangles, 0); mesh.RecalculateNormals(); mesh.RecalculateBounds();
        return mesh;
    }
    public static void ReadGeometry(string obj, out List<Vector3> vertices, out List<int> triangles)
    {
        vertices = new List<Vector3>();
        triangles = new List<int>();
        foreach (string row in obj.Split('\n'))
        {
            string text = row.Split('#')[0].Trim();
            string[] fields = text.Split(new[] { ' ', '\t', '\r' }, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length == 0) continue;
            if (fields[0] == "v")
            {
                if (fields.Length < 4) throw new FormatException("Vertice OBJ incompleto.");
                float x = float.Parse(fields[1], Invariant), y = float.Parse(fields[2], Invariant), z = float.Parse(fields[3], Invariant);
                if (float.IsNaN(x) || float.IsInfinity(x) || float.IsNaN(y) || float.IsInfinity(y) || float.IsNaN(z) || float.IsInfinity(z)) throw new FormatException("Vertice OBJ non finito.");
                vertices.Add(new Vector3(x, y, -z));
            }
            else if (fields[0] == "f")
            {
                if (fields.Length < 4) throw new FormatException("Faccia OBJ incompleta.");
                var face = new int[fields.Length - 1];
                for (int i = 1; i < fields.Length; i++)
                {
                    int index = int.Parse(fields[i].Split('/')[0], Invariant);
                    index = index < 0 ? vertices.Count + index : index - 1;
                    if (index < 0 || index >= vertices.Count) throw new FormatException("Indice OBJ fuori intervallo.");
                    face[i - 1] = index;
                }
                for (int i = 1; i < face.Length - 1; i++)
                { triangles.Add(face[0]); triangles.Add(face[i + 1]); triangles.Add(face[i]); }
            }
        }
        if (vertices.Count == 0 || triangles.Count == 0) throw new FormatException("Il server non ha restituito una mesh OBJ valida.");
    }
}
