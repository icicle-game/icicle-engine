using Icicle.Render.Pools;

namespace Icicle.Importers;

/// <summary>
/// Welds vertices by exact spatial position (treating <c>-0.0f</c> as <c>+0.0f</c>) and computes
/// area-weighted smooth normals packed as octahedral <c>snorm16x2</c> so hull outlines stay closed
/// across hard edges.
/// </summary>
public static class OutlineNormals
{
    public static uint[] Bake(ReadOnlySpan<float> positions, IReadOnlyList<uint[]> triangleLists)
    {
        ArgumentNullException.ThrowIfNull(triangleLists);
        if (positions.Length % 3 != 0)
            throw new ArgumentException("positions length must be a multiple of 3.", nameof(positions));

        int vertexCount = positions.Length / 3;
        if (vertexCount == 0)
            return [];

        int[] rows = new int[positions.Length];
        for (int i = 0; i < positions.Length; i++)
            rows[i] = RowIds.CanonicalFloatBits(positions[i]);

        (uint[] weld, uint[] first) = RowIds.Compute(rows, 3);
        double[] sums = new double[first.Length * 3];

        for (int listIdx = 0; listIdx < triangleLists.Count; listIdx++)
        {
            uint[] indices = triangleLists[listIdx];
            int triEnd = indices.Length - (indices.Length % 3);
            for (int i = 0; i < triEnd; i += 3)
            {
                uint a = indices[i];
                uint b = indices[i + 1];
                uint c = indices[i + 2];
                if (a >= (uint)vertexCount || b >= (uint)vertexCount || c >= (uint)vertexCount)
                {
                    uint bad = a >= (uint)vertexCount ? a : b >= (uint)vertexCount ? b : c;
                    throw new ArgumentOutOfRangeException(
                        nameof(triangleLists),
                        $"Triangle index {bad} is out of range for {vertexCount} vertices.");
                }

                int pa = (int)a * 3;
                int pb = (int)b * 3;
                int pc = (int)c * 3;
                double e1x = (double)positions[pb] - positions[pa];
                double e1y = (double)positions[pb + 1] - positions[pa + 1];
                double e1z = (double)positions[pb + 2] - positions[pa + 2];
                double e2x = (double)positions[pc] - positions[pa];
                double e2y = (double)positions[pc + 1] - positions[pa + 1];
                double e2z = (double)positions[pc + 2] - positions[pa + 2];

                // Unnormalized cross product weights each triangle by twice its area.
                double nx = e1y * e2z - e1z * e2y;
                double ny = e1z * e2x - e1x * e2z;
                double nz = e1x * e2y - e1y * e2x;

                int wa = (int)weld[a] * 3;
                int wb = (int)weld[b] * 3;
                int wc = (int)weld[c] * 3;
                sums[wa] += nx; sums[wa + 1] += ny; sums[wa + 2] += nz;
                sums[wb] += nx; sums[wb + 1] += ny; sums[wb + 2] += nz;
                sums[wc] += nx; sums[wc + 1] += ny; sums[wc + 2] += nz;
            }
        }

        uint[] output = new uint[vertexCount];
        for (int v = 0; v < vertexCount; v++)
        {
            int w = (int)weld[v] * 3;
            double sx = sums[w];
            double sy = sums[w + 1];
            double sz = sums[w + 2];
            double l1 = Math.Abs(sx) + Math.Abs(sy) + Math.Abs(sz);
            output[v] = l1 > 0.0 && double.IsFinite(l1)
                ? Octahedral.Encode((float)(sx / l1), (float)(sy / l1), (float)(sz / l1))
                : Octahedral.NoOutlineNormal;
        }
        return output;
    }
}
