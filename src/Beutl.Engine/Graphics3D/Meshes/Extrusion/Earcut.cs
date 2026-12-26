// A C# port of mapbox/earcut v3.2.4 (src/earcut.js): https://github.com/mapbox/earcut
// Copyright (c) 2026, Mapbox. Licensed under the ISC License; the notice is in THIRD_PARTY_NOTICES.md.
//
// The algorithm, the order of the functions and the comments follow upstream so the two stay comparable.
// The port differs only where C# requires it:
// - Coordinates are doubles. flatten() and refine() are not ported.
// - The state upstream keeps at module level lives in a Triangulator created for each call, so calls on
//   different threads share nothing.
// - The holes are sorted with a total order whose ties keep the input order. Upstream relies on a stable
//   sort, and on JavaScript's sort reading the NaN slope of a zero-length edge as a tie.
// - The bridge index grows its arrays if its upper bound is ever exceeded, where a typed array would drop
//   the write.

namespace Beutl.Graphics3D.Meshes;

/// <summary>
/// Triangulates polygons with holes by ear clipping, ported from mapbox/earcut v3.2.4.
/// </summary>
internal static class Earcut
{
    // JavaScript's Number.EPSILON (2^-52), which is not double.Epsilon.
    private const double NumberEpsilon = 2.220446049250313e-16;

    /// <summary>
    /// Triangulates a polygon given as a flat array of vertex coordinates.
    /// </summary>
    /// <param name="data">The flat array of vertex coordinates.</param>
    /// <param name="holeIndices">The indices (in vertices, not coordinates) where each hole ring starts.</param>
    /// <param name="dim">The number of coordinates per vertex in <paramref name="data"/>.</param>
    /// <returns>The triangles as triplets of vertex indices into <paramref name="data"/>.</returns>
    public static List<int> Triangulate(ReadOnlySpan<double> data, ReadOnlySpan<int> holeIndices = default, int dim = 2)
    {
        return new Triangulator().Triangulate(data, holeIndices, dim);
    }

    /// <summary>
    /// A vertex in a circular doubly linked list representing a polygon ring. <see cref="Prev"/> and
    /// <see cref="Next"/> are always linked right after the node is created; <see cref="PrevZ"/> and
    /// <see cref="NextZ"/> are the z-order list links and are null at the ends.
    /// </summary>
    private sealed class Node(int i, double x, double y)
    {
        // vertex index in the coordinates array
        public readonly int I = i;

        // vertex coordinates
        public readonly double X = x;
        public readonly double Y = y;

        // previous and next vertex nodes in the polygon ring
        public Node Prev = null!;
        public Node Next = null!;

        // z-order curve value; doubles as the owning block index during EliminateHoles
        public int Z;

        // previous and next nodes in z-order
        public Node? PrevZ;
        public Node? NextZ;
    }

    private sealed class Triangulator
    {
        // edges per block of the hole-bridge index
        private const int K = 16;

        // single-vertex holes to preserve through FilterPoints (steiner points); kept off the Node
        // shape since they're rare — the empty-set fast path means non-steiner inputs pay nothing
        private readonly HashSet<Node> _steiners = [];

        // set by FilterPoints whenever it removes at least one node; read by EarcutLinked's stall
        // handler to decide whether another clip pass is worth attempting before the costlier stages
        private bool _filteredOut;

        // true only while EliminateHoles merges holes, so RemoveNode keeps the block index live (GrowBlock)
        private bool _indexActive;

        private double[] _blockBBox = []; // [minX,minY,maxX,maxY] per block
        private int _numBlocks;
        private Node[] _blockHead = []; // first node of each block's segment
        private Node[] _blockStop = []; // node just past each block's segment (exclusive walk bound)

        // scratch buffers grown on demand: two node-ref arrays that ping-pong during the radix passes,
        // plus parallel z-value arrays so the passes read z from contiguous memory instead of
        // dereferencing each node. 256-entry histogram for 8-bit digits
        private Node[] _sortArr = [];
        private Node[] _sortBuf = [];
        private uint[] _zArr = [];
        private uint[] _zBuf = [];
        private readonly int[] _counts = new int[256];

        public List<int> Triangulate(ReadOnlySpan<double> data, ReadOnlySpan<int> holeIndices, int dim)
        {
            bool hasHoles = holeIndices.Length > 0;
            int outerLen = hasHoles ? holeIndices[0] * dim : data.Length;

            Node? outerNode = LinkedList(data, 0, outerLen, dim, true);
            var triangles = new List<int>();

            if (outerNode == null || outerNode.Next == outerNode.Prev)
                return triangles;

            double minX = 0,
                minY = 0,
                invSize = 0;

            if (hasHoles)
                outerNode = EliminateHoles(data, holeIndices, outerNode, dim);

            // if the shape is not too simple, we'll use z-order curve hash later; calculate polygon bbox
            if (data.Length > 80 * dim)
            {
                minX = data[0];
                minY = data[1];
                double maxX = minX;
                double maxY = minY;

                for (int i = dim; i < outerLen; i += dim)
                {
                    double x = data[i];
                    double y = data[i + 1];
                    if (x < minX)
                        minX = x;
                    if (y < minY)
                        minY = y;
                    if (x > maxX)
                        maxX = x;
                    if (y > maxY)
                        maxY = y;
                }

                // minX, minY and invSize are later used to transform coords into integers for z-order calculation
                invSize = Math.Max(maxX - minX, maxY - minY);
                invSize = invSize != 0 ? 32767 / invSize : 0;
            }

            EarcutLinked(outerNode, triangles, minX, minY, invSize);

            return triangles;
        }

        // create a circular doubly linked list from polygon points in the specified winding order
        private Node? LinkedList(ReadOnlySpan<double> data, int start, int end, int dim, bool clockwise)
        {
            Node? last = null;

            if (clockwise == (SignedArea(data, start, end, dim) > 0))
            {
                for (int i = start; i < end; i += dim)
                    last = InsertNode(i / dim, data[i], data[i + 1], last);
            }
            else
            {
                for (int i = end - dim; i >= start; i -= dim)
                    last = InsertNode(i / dim, data[i], data[i + 1], last);
            }

            if (last != null && PointEquals(last, last.Next))
            {
                RemoveNode(last);
                last = last.Next;
            }

            return last;
        }

        // Remove collinear or coincident points; removability depends only on a node's immediate
        // neighbors, so we sweep forward and re-check the predecessor after each removal. With no `end`
        // we sweep the whole ring, lapping until nothing is removable (the fixpoint the clipper needs).
        // With an explicit `end` we heal only the dirty window around a bridge/diagonal cut, stopping at
        // `end` rather than lapping — O(window) instead of O(ring).
        private Node FilterPoints(Node start, Node? end = null)
        {
            end ??= start;
            bool full = end == start;

            Node p = start;
            bool again;
            do
            {
                again = false;
                if (
                    p != p.Next
                    && (_steiners.Count == 0 || !_steiners.Contains(p))
                    && (PointEquals(p, p.Next) || Area(p.Prev, p, p.Next) == 0)
                )
                {
                    if (full || p == end)
                        end = p.Prev; // pull the stop bound back past the removal
                    _filteredOut = true;
                    RemoveNode(p);
                    p = p.Prev; // re-check the predecessor
                    again = true;
                }
                else if (full || p != end)
                {
                    p = p.Next;
                    again = !full; // local heal: keep looping until the sweep reaches end
                }
            } while (again || p != end);

            return end;
        }

        // main ear slicing loop which triangulates a polygon (given as a linked list)
        private void EarcutLinked(Node ear, List<int> triangles, double minX, double minY, double invSize)
        {
            bool hashed = IsTruthy(invSize);

            // interlink polygon nodes in z-order
            if (hashed)
                IndexCurve(ear, minX, minY, invSize);

            Node stop = ear;
            bool cured = false;

            // iterate through ears, slicing them one by one
            while (ear.Prev != ear.Next)
            {
                Node prev = ear.Prev;
                Node next = ear.Next;

                if (Area(prev, ear, next) < 0 && (hashed ? IsEarHashed(ear, minX, minY, invSize) : IsEar(ear)))
                {
                    // cut off the triangle
                    triangles.Add(prev.I);
                    triangles.Add(ear.I);
                    triangles.Add(next.I);

                    RemoveNode(ear);
                    ear = next;
                    stop = next;
                    continue;
                }

                ear = next;

                // if we looped through the whole remaining polygon and can't find any more ears
                if (ear == stop)
                {
                    // try filtering collinear/coincident points and slicing again — repeat as long as
                    // filtering actually removes nodes, since each removal can expose new ears
                    _filteredOut = false;
                    ear = FilterPoints(ear);
                    if (_filteredOut)
                    {
                        stop = ear;
                        continue;
                    }

                    // filtering is exhausted: cure small local self-intersections once, then retry
                    if (!cured)
                    {
                        ear = CureLocalIntersections(ear, triangles);
                        stop = ear;
                        cured = true;
                        continue;
                    }

                    // as a last resort, try splitting the remaining polygon into two
                    SplitEarcut(ear, triangles, minX, minY, invSize);
                    break;
                }
            }
        }

        // check whether a polygon node forms a valid ear with adjacent nodes
        private static bool IsEar(Node ear)
        {
            // reflex check (Area(a, b, c) >= 0) is hoisted into the EarcutLinked caller
            Node a = ear.Prev,
                b = ear,
                c = ear.Next;
            double ax = a.X,
                bx = b.X,
                cx = c.X,
                ay = a.Y,
                by = b.Y,
                cy = c.Y;
            // triangle bbox
            double x0 = Math.Min(ax, Math.Min(bx, cx));
            double y0 = Math.Min(ay, Math.Min(by, cy));
            double x1 = Math.Max(ax, Math.Max(bx, cx));
            double y1 = Math.Max(ay, Math.Max(by, cy));

            // make sure we don't have other points inside the potential ear
            Node p = c.Next;
            while (p != a)
            {
                if (
                    p.X >= x0
                    && p.X <= x1
                    && p.Y >= y0
                    && p.Y <= y1
                    && !(ax == p.X && ay == p.Y)
                    && PointInTriangle(ax, ay, bx, by, cx, cy, p.X, p.Y)
                    && Area(p.Prev, p, p.Next) >= 0
                )
                    return false;
                p = p.Next;
            }

            return true;
        }

        private static bool IsEarHashed(Node ear, double minX, double minY, double invSize)
        {
            // reflex check is hoisted into the EarcutLinked caller (see IsEar)
            Node a = ear.Prev,
                b = ear,
                c = ear.Next;
            double ax = a.X,
                bx = b.X,
                cx = c.X,
                ay = a.Y,
                by = b.Y,
                cy = c.Y;
            // triangle bbox
            double x0 = Math.Min(ax, Math.Min(bx, cx));
            double y0 = Math.Min(ay, Math.Min(by, cy));
            double x1 = Math.Max(ax, Math.Max(bx, cx));
            double y1 = Math.Max(ay, Math.Max(by, cy));
            // z-order range for the current triangle bbox;
            int minZ = ZOrder(x0, y0, minX, minY, invSize);
            int maxZ = ZOrder(x1, y1, minX, minY, invSize);

            Node? p = ear.PrevZ;
            while (p != null && p.Z >= minZ)
            {
                // look for points inside the triangle in decreasing z-order
                if (
                    p.X >= x0
                    && p.X <= x1
                    && p.Y >= y0
                    && p.Y <= y1
                    && p != c
                    && !(ax == p.X && ay == p.Y)
                    && PointInTriangle(ax, ay, bx, by, cx, cy, p.X, p.Y)
                    && Area(p.Prev, p, p.Next) >= 0
                )
                    return false;
                p = p.PrevZ;
            }

            Node? n = ear.NextZ;
            while (n != null && n.Z <= maxZ)
            {
                // look for points in increasing z-order
                if (
                    n.X >= x0
                    && n.X <= x1
                    && n.Y >= y0
                    && n.Y <= y1
                    && n != c
                    && !(ax == n.X && ay == n.Y)
                    && PointInTriangle(ax, ay, bx, by, cx, cy, n.X, n.Y)
                    && Area(n.Prev, n, n.Next) >= 0
                )
                    return false;
                n = n.NextZ;
            }

            return true;
        }

        // go through all polygon nodes and cure small local self-intersections
        private Node CureLocalIntersections(Node start, List<int> triangles)
        {
            Node p = start;
            bool cured = false;
            do
            {
                Node a = p.Prev;
                Node b = p.Next.Next;

                if (Intersects(a, p, p.Next, b, false) && LocallyInside(a, b) && LocallyInside(b, a))
                {
                    triangles.Add(a.I);
                    triangles.Add(p.I);
                    triangles.Add(b.I);

                    // remove two nodes involved
                    RemoveNode(p);
                    RemoveNode(p.Next);

                    p = start = b;
                    cured = true;
                }

                p = p.Next;
            } while (p != start);

            return cured ? FilterPoints(p) : p;
        }

        // try splitting polygon into two and triangulate them independently
        private void SplitEarcut(Node start, List<int> triangles, double minX, double minY, double invSize)
        {
            // look for a valid diagonal that divides the polygon into two
            Node a = start;
            do
            {
                Node b = a.Next.Next;
                while (b != a.Prev)
                {
                    if (a.I != b.I && IsValidDiagonal(a, b))
                    {
                        // split the polygon in two by the diagonal
                        Node c = SplitPolygon(a, b);

                        // filter colinear points around the cuts
                        a = FilterPoints(a, a.Next);
                        c = FilterPoints(c, c.Next);

                        // run earcut on each half
                        EarcutLinked(a, triangles, minX, minY, invSize);
                        EarcutLinked(c, triangles, minX, minY, invSize);
                        return;
                    }

                    b = b.Next;
                }

                a = a.Next;
            } while (a != start);
        }

        // link every hole into the outer loop, producing a single-ring polygon without holes
        private Node EliminateHoles(ReadOnlySpan<double> data, ReadOnlySpan<int> holeIndices, Node outerNode, int dim)
        {
            var queue = new List<(Node Node, int Order)>(holeIndices.Length);

            for (int i = 0, len = holeIndices.Length; i < len; i++)
            {
                int start = holeIndices[i] * dim;
                int end = i < len - 1 ? holeIndices[i + 1] * dim : data.Length;
                Node list = LinkedList(data, start, end, dim, false)!;
                if (list == list.Next)
                    _steiners.Add(list);
                queue.Add((GetLeftmost(list), i));
            }

            // List.Sort is unstable; ties keep the input order, as upstream's stable sort does
            queue.Sort(
                static (a, b) =>
                {
                    int result = CompareXYSlope(a.Node, b.Node);
                    return result != 0 ? result : a.Order.CompareTo(b.Order);
                }
            );

            // block-bbox index for FindHoleBridge, grown append-only as holes merge (see notes
            // above BuildBlockIndex). Seed it with the outer ring, then append each merged hole.
            BuildBlockIndex(data.Length / dim, holeIndices.Length);
            IndexSegment(outerNode, outerNode);

            // process holes from left to right; _indexActive lets RemoveNode keep block bboxes live as
            // FilterPoints heals edges during merges (see GrowBlock)
            _indexActive = true;
            for (int i = 0; i < queue.Count; i++)
            {
                outerNode = EliminateHole(queue[i].Node, outerNode);
            }

            _indexActive = false;

            // collapse collinear/coincident points across the whole merged ring once before clipping
            return FilterPoints(outerNode);
        }

        private static int CompareXYSlope(Node a, Node b)
        {
            // when the left-most point of 2 holes meet at a vertex, sort the holes counterclockwise so that when we find
            // the bridge to the outer shell is always the point that they meet at.
            int result = a.X.CompareTo(b.X);
            if (result != 0)
                return result;

            result = a.Y.CompareTo(b.Y);
            if (result != 0)
                return result;

            // double.CompareTo puts a NaN slope first where JavaScript would read it as a tie,
            // which keeps the comparison a total order
            return Slope(a).CompareTo(Slope(b));

            static double Slope(Node n) => (n.Next.Y - n.Y) / (n.Next.X - n.X);
        }

        // find a bridge between vertices that connects hole with an outer ring and link it
        private Node EliminateHole(Node hole, Node outerNode)
        {
            Node? bridge = FindHoleBridge(hole, outerNode);
            if (bridge == null)
            {
                return outerNode;
            }

            Node bridgeReverse = SplitPolygon(bridge, hole);

            // index the merged-in segment before filtering: in ring order the splice runs
            // bridge -> hole -> bridgeReverse -> bridge2 -> (bridge's old next), covering the
            // hole's edges and both new slit edges. FilterPoints below only drops collinear /
            // coincident points, so these bboxes stay valid (conservative) supersets.
            Node bridge2 = bridgeReverse.Next;
            IndexSegment(bridge, bridge2.Next);

            // heal collinear/coincident points around the two new slit edges
            FilterPoints(bridgeReverse, bridgeReverse.Next);
            return FilterPoints(bridge, bridge.Next);
        }

        // Block-bbox index for FindHoleBridge (issue #183): one [minX,minY,maxX,maxY] bbox per K
        // consecutive ring edges, in a flat array, so the leftward-ray scan can skip whole
        // blocks in O(1) instead of walking the entire merged ring. Grown append-only — the outer
        // ring seeds it, then each merged hole appends a segment (head node, stop node, K-blocks
        // over head..stop); independent segments, not a ring tiling, since splices land mid-ring.
        //
        // FilterPoints only drops collinear/coincident points, so a stale bbox stays a conservative
        // superset of its live edges (never a false skip); the scan skips dead nodes (p.Prev.Next !=
        // p) and lazily advances a dead stop. Blocks are scanned in append (not ring) order, so the
        // chosen bridge can differ from the un-indexed code — a different but equally valid result.
        private void BuildBlockIndex(int maxNodes, int numHoles)
        {
            // upper bound: every input node indexed once, +2 bridge nodes per hole, plus a partial
            // trailing block per appended segment (outer ring + one per hole)
            int maxBlocks = (maxNodes + 2 * numHoles + K - 1) / K + numHoles + 2;
            if (_blockBBox.Length < maxBlocks * 4)
                _blockBBox = new double[maxBlocks * 4];
            if (_blockHead.Length < maxBlocks)
            {
                _blockHead = new Node[maxBlocks];
                _blockStop = new Node[maxBlocks];
            }

            _numBlocks = 0;
        }

        // index the ring run head..stop (exclusive) as ceil(len / K) blocks; head == stop means
        // the whole ring. each block's bbox covers both endpoints of every edge it owns.
        private void IndexSegment(Node head, Node stop)
        {
            Node p = head;
            do
            {
                int b = _numBlocks++;
                if (b == _blockHead.Length)
                {
                    int capacity = Math.Max(4, b * 2);
                    Array.Resize(ref _blockHead, capacity);
                    Array.Resize(ref _blockStop, capacity);
                    Array.Resize(ref _blockBBox, capacity * 4);
                }

                _blockHead[b] = p;
                double minX = p.X,
                    minY = p.Y,
                    maxX = p.X,
                    maxY = p.Y;
                int k = 0;
                do
                {
                    Node c = p.Next; // edge p->c; bbox must bound both endpoints
                    p.Z = b; // reuse Z as the owning block during EliminateHoles (see GrowBlock)
                    if (c.X < minX)
                        minX = c.X;
                    if (c.X > maxX)
                        maxX = c.X;
                    if (c.Y < minY)
                        minY = c.Y;
                    if (c.Y > maxY)
                        maxY = c.Y;
                    p = c;
                } while (++k < K && p != stop);

                _blockStop[b] = p;
                int g = b * 4;
                _blockBBox[g] = minX;
                _blockBBox[g + 1] = minY;
                _blockBBox[g + 2] = maxX;
                _blockBBox[g + 3] = maxY;
            } while (p != stop);
        }

        // when FilterPoints heals an edge head->tail (removing the collinear node between them), the
        // healed edge can extend past head's frozen block bbox if its old far endpoint lived in another
        // block; grow head's block bbox to cover tail so the leftward-ray prune can't false-skip it.
        private void GrowBlock(Node head, Node tail)
        {
            int g = head.Z * 4;
            if (tail.X < _blockBBox[g])
                _blockBBox[g] = tail.X;
            if (tail.Y < _blockBBox[g + 1])
                _blockBBox[g + 1] = tail.Y;
            if (tail.X > _blockBBox[g + 2])
                _blockBBox[g + 2] = tail.X;
            if (tail.Y > _blockBBox[g + 3])
                _blockBBox[g + 3] = tail.Y;
        }

        private Node LiveBlockStop(int b)
        {
            Node stop = _blockStop[b];
            while (stop.Prev.Next != stop)
                stop = stop.Next;
            _blockStop[b] = stop;
            return stop;
        }

        // the block's head node can be removed by FilterPoints during merges; advance it to the next
        // live node so the walk doesn't start on (and immediately terminate at) a dead node. For the
        // single full-ring seed block (head == stop) the same forward advance keeps them equal, so the
        // do-while still laps the whole ring instead of collapsing to an empty walk.
        private Node LiveBlockHead(int b)
        {
            Node head = _blockHead[b];
            while (head.Prev.Next != head)
                head = head.Next;
            _blockHead[b] = head;
            return head;
        }

        // David Eberly's algorithm for finding a bridge between hole and outer polygon
        private Node? FindHoleBridge(Node hole, Node outerNode)
        {
            Node p = outerNode;
            double hx = hole.X;
            double hy = hole.Y;
            double qx = double.NegativeInfinity;
            Node? m = null;

            // find a segment intersected by a ray from the hole's leftmost point to the left;
            // segment's endpoint with lesser x will be potential connection point
            // unless they intersect at a vertex, then choose the vertex
            if (PointEquals(hole, p))
                return p;

            // scan blocks; skip any whose bbox can't hold a crossing that beats qx and lies left
            // of hx (the prune Morton order can't express — explicit per-axis [minY,maxY]/[minX,maxX])
            for (int b = 0, g = 0; b < _numBlocks; b++, g += 4)
            {
                if (hy < _blockBBox[g + 1] || hy > _blockBBox[g + 3] || _blockBBox[g] > hx || _blockBBox[g + 2] <= qx)
                    continue;

                // ensure the walk's exclusive bound is live so we don't overrun into other blocks
                Node stop = LiveBlockStop(b);

                p = LiveBlockHead(b);
                do
                {
                    if (p.Prev.Next == p)
                    {
                        // skip nodes removed by FilterPoints (stale in the index)
                        if (PointEquals(hole, p.Next))
                            return p.Next;
                        else if (hy <= p.Y && hy >= p.Next.Y && p.Next.Y != p.Y)
                        {
                            double x = p.X + (hy - p.Y) * (p.Next.X - p.X) / (p.Next.Y - p.Y);
                            if (x <= hx && x > qx)
                            {
                                qx = x;
                                m = p.X < p.Next.X ? p : p.Next;
                                if (x == hx)
                                    return m; // hole touches outer segment; pick leftmost endpoint
                            }
                        }
                    }

                    p = p.Next;
                } while (p != stop);
            }

            if (m == null)
                return null;

            // look for points inside the triangle of hole point, segment intersection and endpoint;
            // if there are no points found, we have a valid connection;
            // otherwise choose the point of the minimum angle with the ray as connection point

            double mx = m.X;
            double my = m.Y;
            double tminY = Math.Min(hy, my); // the triangle's y span; x span is [mx, hx]
            double tmaxY = Math.Max(hy, my);
            double tanMin = double.PositiveInfinity;

            // scan the same blocks; skip any whose bbox can't overlap the triangle's [mx,hx]×[tminY,tmaxY] box
            for (int b = 0, g = 0; b < _numBlocks; b++, g += 4)
            {
                if (
                    _blockBBox[g + 2] < mx
                    || _blockBBox[g] > hx
                    || _blockBBox[g + 3] < tminY
                    || _blockBBox[g + 1] > tmaxY
                )
                    continue;

                Node stop = LiveBlockStop(b);

                p = LiveBlockHead(b);
                do
                {
                    if (
                        p.Prev.Next == p
                        && hx >= p.X
                        && p.X >= mx
                        && hx != p.X
                        && // skip dead nodes
                        PointInTriangle(hy < my ? hx : qx, hy, mx, my, hy < my ? qx : hx, hy, p.X, p.Y)
                    )
                    {
                        double tan = Math.Abs(hy - p.Y) / (hx - p.X); // tangential

                        // if hole point sits on p's horizontal edge (T-junction touch): the bridge runs
                        // along that edge — LocallyInside rejects it as collinear, but it's valid
                        if (
                            (LocallyInside(p, hole) || (p.Y == hy && p.Next.Y == hy && p.Next.X > hx))
                            && (
                                tan < tanMin
                                || (tan == tanMin && (p.X > m.X || (p.X == m.X && SectorContainsSector(m, p))))
                            )
                        )
                        {
                            m = p;
                            tanMin = tan;
                        }
                    }

                    p = p.Next;
                } while (p != stop);
            }

            return m;
        }

        // whether sector in vertex m contains sector in vertex p in the same coordinates
        private static bool SectorContainsSector(Node m, Node p)
        {
            return Area(m.Prev, m, p.Prev) < 0 && Area(p.Next, m, m.Next) < 0;
        }

        // interlink polygon nodes in z-order: collect into an array, sort by z, relink
        private void IndexCurve(Node start, double minX, double minY, double invSize)
        {
            Node p = start;
            int n = 0;
            do
            {
                // always (re)compute: Z may still hold a block index left over from EliminateHoles
                p.Z = ZOrder(p.X, p.Y, minX, minY, invSize);
                if (n == _sortArr.Length)
                    Array.Resize(ref _sortArr, Math.Max(64, n * 2));
                _sortArr[n++] = p;
                p = p.Next;
            } while (p != start);

            SortNodes(n);

            Node? prev = null;
            for (int i = 0; i < n; i++)
            {
                Node node = _sortArr[i];
                node.PrevZ = prev;
                if (prev != null)
                    prev.NextZ = node;
                prev = node;
            }

            prev!.NextZ = null;

            // drop the node refs but keep the capacity
            Array.Clear(_sortArr, 0, n);
            Array.Clear(_sortBuf, 0, Math.Min(n, _sortBuf.Length));
        }

        // sort the first n nodes of _sortArr by z, in place: insertion sort for small n (cheaper
        // than histogram setup), else LSD radix in four 8-bit passes (covering z's 30 bits)
        private void SortNodes(int n)
        {
            if (n <= 32)
            {
                for (int i = 1; i < n; i++)
                {
                    Node node = _sortArr[i];
                    int z = node.Z;
                    int j = i - 1;
                    while (j >= 0 && _sortArr[j].Z > z)
                    {
                        _sortArr[j + 1] = _sortArr[j];
                        j--;
                    }

                    _sortArr[j + 1] = node;
                }

                return;
            }

            if (_zArr.Length < n)
            {
                _zArr = new uint[n];
                _zBuf = new uint[n];
                _sortBuf = new Node[n];
            }

            for (int i = 0; i < n; i++)
                _zArr[i] = (uint)_sortArr[i].Z;

            // even pass count lands the sorted result back in _sortArr
            RadixPass(n, _sortArr, _zArr, _sortBuf, _zBuf, 0);
            RadixPass(n, _sortBuf, _zBuf, _sortArr, _zArr, 8);
            RadixPass(n, _sortArr, _zArr, _sortBuf, _zBuf, 16);
            RadixPass(n, _sortBuf, _zBuf, _sortArr, _zArr, 24);
        }

        // one LSD radix pass: stably scatter the first n nodes (and their z) from src to dst,
        // bucketed by the 8-bit digit of z at the given bit shift
        private void RadixPass(int n, Node[] src, uint[] srcZ, Node[] dst, uint[] dstZ, int shift)
        {
            Array.Clear(_counts);
            for (int i = 0; i < n; i++)
                _counts[(srcZ[i] >> shift) & 0xff]++;
            // turn per-bucket counts into start offsets (prefix sum)
            int sum = 0;
            for (int b = 0; b < 256; b++)
            {
                int c = _counts[b];
                _counts[b] = sum;
                sum += c;
            }

            for (int i = 0; i < n; i++)
            {
                uint z = srcZ[i];
                int pos = _counts[(z >> shift) & 0xff]++;
                dst[pos] = src[i];
                dstZ[pos] = z;
            }
        }

        // z-order of a point given coords and inverse of the longer side of data bbox
        private static int ZOrder(double x, double y, double minX, double minY, double invSize)
        {
            // coords are transformed into non-negative 15-bit integer range
            int ix = (int)((x - minX) * invSize);
            int iy = (int)((y - minY) * invSize);

            ix = (ix | (ix << 8)) & 0x00FF00FF;
            ix = (ix | (ix << 4)) & 0x0F0F0F0F;
            ix = (ix | (ix << 2)) & 0x33333333;
            ix = (ix | (ix << 1)) & 0x55555555;

            iy = (iy | (iy << 8)) & 0x00FF00FF;
            iy = (iy | (iy << 4)) & 0x0F0F0F0F;
            iy = (iy | (iy << 2)) & 0x33333333;
            iy = (iy | (iy << 1)) & 0x55555555;

            return ix | (iy << 1);
        }

        // find the leftmost node of a polygon ring
        private static Node GetLeftmost(Node start)
        {
            Node p = start,
                leftmost = start;
            do
            {
                if (p.X < leftmost.X || (p.X == leftmost.X && p.Y < leftmost.Y))
                    leftmost = p;
                p = p.Next;
            } while (p != start);

            return leftmost;
        }

        // check if a point lies within a convex triangle
        private static bool PointInTriangle(
            double ax,
            double ay,
            double bx,
            double by,
            double cx,
            double cy,
            double px,
            double py
        )
        {
            return (cx - px) * (ay - py) >= (ax - px) * (cy - py)
                && (ax - px) * (by - py) >= (bx - px) * (ay - py)
                && (bx - px) * (cy - py) >= (cx - px) * (by - py);
        }

        // check if a diagonal between two polygon nodes is valid (lies in polygon interior)
        private static bool IsValidDiagonal(Node a, Node b)
        {
            bool zeroLength = PointEquals(a, b) && Area(a.Prev, a, a.Next) > 0 && Area(b.Prev, b, b.Next) > 0; // degenerate case
            return a.Next.I != b.I
                && (
                    zeroLength
                    || LocallyInside(a, b)
                        && LocallyInside(b, a)
                        && // locally visible
                        (Area(a.Prev, a, b.Prev) != 0 || Area(a, b.Prev, b) != 0)
                )
                && // no opposite-facing sectors
                !IntersectsPolygon(a, b)
                && (zeroLength || MiddleInside(a, b)); // doesn't intersect other edges, diagonal inside polygon
        }

        // signed area of a triangle
        private static double Area(Node p, Node q, Node r)
        {
            return (q.Y - p.Y) * (r.X - q.X) - (q.X - p.X) * (r.Y - q.Y);
        }

        // check if two points are equal
        private static bool PointEquals(Node p1, Node p2)
        {
            return p1.X == p2.X && p1.Y == p2.Y;
        }

        // check if two segments intersect; by default includes collinear boundary touches
        private static bool Intersects(Node p1, Node q1, Node p2, Node q2, bool includeBoundary = true)
        {
            double o1 = Area(p1, q1, p2);
            double o2 = Area(p1, q1, q2);
            double o3 = Area(p2, q2, p1);
            double o4 = Area(p2, q2, q1);

            if (((o1 > 0 && o2 < 0) || (o1 < 0 && o2 > 0)) && ((o3 > 0 && o4 < 0) || (o3 < 0 && o4 > 0)))
                return true;

            if (!includeBoundary)
                return false;

            if (o1 == 0 && OnSegment(p1, p2, q1))
                return true; // p1, q1 and p2 are collinear and p2 lies on p1q1
            if (o2 == 0 && OnSegment(p1, q2, q1))
                return true; // p1, q1 and q2 are collinear and q2 lies on p1q1
            if (o3 == 0 && OnSegment(p2, p1, q2))
                return true; // p2, q2 and p1 are collinear and p1 lies on p2q2
            if (o4 == 0 && OnSegment(p2, q1, q2))
                return true; // p2, q2 and q1 are collinear and q1 lies on p2q2

            return false;
        }

        // for collinear points p, q, r, check if point q lies on segment pr
        private static bool OnSegment(Node p, Node q, Node r)
        {
            return q.X <= Math.Max(p.X, r.X)
                && q.X >= Math.Min(p.X, r.X)
                && q.Y <= Math.Max(p.Y, r.Y)
                && q.Y >= Math.Min(p.Y, r.Y);
        }

        // check if a polygon diagonal intersects any polygon segments
        private static bool IntersectsPolygon(Node a, Node b)
        {
            // diagonal bbox; an edge whose bbox can't overlap it can't intersect it, so
            // skip the orientation test for those (the common case — the diagonal is short)
            double minX = Math.Min(a.X, b.X);
            double maxX = Math.Max(a.X, b.X);
            double minY = Math.Min(a.Y, b.Y);
            double maxY = Math.Max(a.Y, b.Y);

            Node p = a;
            do
            {
                Node n = p.Next;
                if (
                    (p.X > maxX && n.X > maxX)
                    || (p.X < minX && n.X < minX)
                    || (p.Y > maxY && n.Y > maxY)
                    || (p.Y < minY && n.Y < minY)
                )
                {
                    p = n;
                    continue;
                }

                if (p.I != a.I && n.I != a.I && p.I != b.I && n.I != b.I && Intersects(p, n, a, b))
                    return true;
                p = n;
            } while (p != a);

            return false;
        }

        // check if a polygon diagonal is locally inside the polygon
        private static bool LocallyInside(Node a, Node b)
        {
            return Area(a.Prev, a, a.Next) < 0
                ? Area(a, b, a.Next) >= 0 && Area(a, a.Prev, b) >= 0
                : Area(a, b, a.Prev) < 0 || Area(a, a.Next, b) < 0;
        }

        // check if the middle point of a polygon diagonal is inside the polygon
        private static bool MiddleInside(Node a, Node b)
        {
            Node p = a;
            bool inside = false;
            double px = (a.X + b.X) / 2;
            double py = (a.Y + b.Y) / 2;
            do
            {
                Node n = p.Next;
                if (((p.Y > py) != (n.Y > py)) && (px < (n.X - p.X) * (py - p.Y) / (n.Y - p.Y) + p.X))
                    inside = !inside;
                p = n;
            } while (p != a);

            return inside;
        }

        // link two polygon vertices with a bridge; if the vertices belong to the same ring, it splits polygon into two;
        // if one belongs to the outer ring and another to a hole, it merges it into a single ring
        private static Node SplitPolygon(Node a, Node b)
        {
            Node a2 = CreateNode(a.I, a.X, a.Y),
                b2 = CreateNode(b.I, b.X, b.Y),
                an = a.Next,
                bp = b.Prev;

            a.Next = b;
            b.Prev = a;

            a2.Next = an;
            an.Prev = a2;

            b2.Next = a2;
            a2.Prev = b2;

            bp.Next = b2;
            b2.Prev = bp;

            return b2;
        }

        // create a node and optionally link it with previous one (in a circular doubly linked list)
        private static Node InsertNode(int i, double x, double y, Node? last)
        {
            Node p = CreateNode(i, x, y);

            if (last == null)
            {
                p.Prev = p;
                p.Next = p;
            }
            else
            {
                p.Next = last.Next;
                p.Prev = last;
                last.Next.Prev = p;
                last.Next = p;
            }

            return p;
        }

        private void RemoveNode(Node p)
        {
            p.Next.Prev = p.Prev;
            p.Prev.Next = p.Next;

            if (p.PrevZ != null)
                p.PrevZ.NextZ = p.NextZ;
            if (p.NextZ != null)
                p.NextZ.PrevZ = p.PrevZ;

            // keep the hole-bridge index's block bboxes covering the healed prev->next edge
            if (_indexActive)
                GrowBlock(p.Prev, p.Next);
        }

        private static Node CreateNode(int i, double x, double y)
        {
            return new Node(i, x, y);
        }

        // JavaScript's truthiness of a number: 0 and NaN are false
        private static bool IsTruthy(double value)
        {
            return value != 0 && !double.IsNaN(value);
        }
    }

    /// <summary>
    /// Returns the relative difference between the polygon area and the area of its triangulation; a value
    /// near 0 means a correct triangulation.
    /// </summary>
    /// <param name="data">The flat array of vertex coordinates passed to <see cref="Triangulate"/>.</param>
    /// <param name="holeIndices">The hole indices passed to <see cref="Triangulate"/>.</param>
    /// <param name="dim">The number of coordinates per vertex in <paramref name="data"/>.</param>
    /// <param name="triangles">The output of <see cref="Triangulate"/>.</param>
    public static double Deviation(
        ReadOnlySpan<double> data,
        ReadOnlySpan<int> holeIndices,
        int dim,
        IReadOnlyList<int> triangles
    )
    {
        bool hasHoles = holeIndices.Length > 0;
        int outerLen = hasHoles ? holeIndices[0] * dim : data.Length;

        double polygonArea = Math.Abs(SignedArea(data, 0, outerLen, dim));
        if (hasHoles)
        {
            for (int i = 0, len = holeIndices.Length; i < len; i++)
            {
                int start = holeIndices[i] * dim;
                int end = i < len - 1 ? holeIndices[i + 1] * dim : data.Length;
                polygonArea -= Math.Abs(SignedArea(data, start, end, dim));
            }
        }

        double trianglesArea = 0;
        for (int i = 0; i < triangles.Count; i += 3)
        {
            int a = triangles[i] * dim;
            int b = triangles[i + 1] * dim;
            int c = triangles[i + 2] * dim;
            trianglesArea += Math.Abs(
                (data[a] - data[c]) * (data[b + 1] - data[a + 1]) - (data[a] - data[b]) * (data[c + 1] - data[a + 1])
            );
        }

        // with no triangles, a polygon area within shoelace roundoff of zero (which scales with the
        // squared coordinate magnitude) means the input was degenerate rather than mistriangulated
        if (trianglesArea == 0)
        {
            double max = 0;
            for (int i = 0; i < data.Length; i += dim)
                max = Math.Max(max, Math.Max(Math.Abs(data[i]), Math.Abs(data[i + 1])));
            return Math.Abs(polygonArea) <= data.Length * max * max * NumberEpsilon ? 0 : 1;
        }

        return Math.Abs((trianglesArea - polygonArea) / polygonArea);
    }

    private static double SignedArea(ReadOnlySpan<double> data, int start, int end, int dim)
    {
        double sum = 0;
        for (int i = start, j = end - dim; i < end; i += dim)
        {
            sum += (data[j] - data[i]) * (data[i + 1] + data[j + 1]);
            j = i;
        }

        return sum;
    }
}
