// STEP, IGES and BREP files, with Open CASCADE.

#include "Output.h"

#include <algorithm>
#include <cmath>
#include <condition_variable>
#include <functional>
#include <iostream>
#include <memory>
#include <mutex>
#include <new>
#include <stdexcept>
#include <thread>
#include <unordered_map>

#include <BRepBndLib.hxx>
#include <BRepLib_ToolTriangulatedShape.hxx>
#include <BRepMesh_IncrementalMesh.hxx>
#include <BRepTools.hxx>
#include <BRep_Builder.hxx>
#include <BRep_Tool.hxx>
#include <Bnd_Box.hxx>
#include <IGESCAFControl_Reader.hxx>
#include <Message.hxx>
#include <Message_Messenger.hxx>
#include <Message_ProgressIndicator.hxx>
#include <Message_ProgressScope.hxx>
#include <NCollection_IndexedDataMap.hxx>
#include <OSD.hxx>
#include <Poly_PolygonOnTriangulation.hxx>
#include <Poly_Triangulation.hxx>
#include <Precision.hxx>
#include <STEPCAFControl_ExternFile.hxx>
#include <STEPCAFControl_Reader.hxx>
#include <ShapeBuild_ReShape.hxx>
#include <ShapeExtend.hxx>
#include <ShapeFix_Shape.hxx>
#include <ShapeProcess.hxx>
#include <Standard_Failure.hxx>
#include <Standard_OutOfMemory.hxx>
#include <Standard_Version.hxx>
#include <TDataStd_Name.hxx>
#include <TDocStd_Document.hxx>
#include <TopExp.hxx>
#include <TopExp_Explorer.hxx>
#include <TopTools_ShapeMapHasher.hxx>
#include <TopoDS.hxx>
#include <TopoDS_Face.hxx>
#include <TopoDS_Iterator.hxx>
#include <XCAFDoc_DocumentTool.hxx>
#include <XCAFDoc_ShapeTool.hxx>
#include <XCAFPrs.hxx>
#include <XCAFPrs_DocumentExplorer.hxx>
#include <XCAFPrs_IndexedDataMapOfShapeStyle.hxx>

namespace
{
// How the time of a large assembly divides: at these shares of it the file has been scanned, its
// entities are in memory, its shapes are built and its triangles are made.
constexpr double Scanned = 0.15, Loaded = 0.45, Built = 0.55, Meshed = 0.95;

/// Open CASCADE's own progress, as the stretch of ours from one share to another.
class Indicator : public Message_ProgressIndicator
{
public:
    Indicator(double from, double to) : _from(from), _to(to) {}

protected:
    void Show(const Message_ProgressScope&, const Standard_Boolean) override
    {
        Report(_from + (_to - _from) * GetPosition());
    }

private:
    double _from, _to;
};

/// Open CASCADE says nothing between the end of the file and its entities being in memory. That
/// takes about twice as long as the scanning did, which this goes by; it never gets ahead of itself.
class Estimate
{
public:
    Estimate(double from, double to) : _thread([this, from, to]
    {
        const ULONGLONG start = GetTickCount64();
        ULONGLONG scanned = 0;
        std::unique_lock<std::mutex> lock(_gate);
        while (!_over.wait_for(lock, std::chrono::milliseconds(200), [this] { return _done; }))
        {
            const ULONGLONG now = GetTickCount64();
            if (Reported() < static_cast<uint32_t>(from * 100)) continue;
            if (!scanned) scanned = now;
            const double expected = 2.0 * std::max<ULONGLONG>(scanned - start, 1);
            Report(from + (to - from) * (1 - std::exp(-1.5 * (now - scanned) / expected)));
        }
    }) {}
    ~Estimate()
    {
        {
            const std::lock_guard<std::mutex> lock(_gate);
            _done = true;
        }
        _over.notify_one();
        _thread.join();
    }

private:
    std::mutex _gate;
    std::condition_variable _over;
    bool _done = false;
    std::thread _thread;
};

struct Surface
{
    TopoDS_Face face;
    Color color;
};

/// An edge as the triangles of one of its faces have it.
struct Edge
{
    Handle(Poly_Triangulation) mesh;
    Handle(Poly_PolygonOnTriangulation) polygon;
    gp_Trsf at;
};

/// What is worked on at a time: a body, or bodies and faces that share edges. Nothing in one is in
/// another, so they can be healed and meshed side by side.
struct Body
{
    TopoDS_Shape shape;
    std::vector<Surface> surfaces;
    std::vector<Edge> edges;
    size_t triangles = 0;
    double size = 0;
};

/// One part as it is modelled, however often it is placed.
struct Part
{
    TopoDS_Shape shape;
    std::vector<Body> bodies;
    size_t triangles = 0;
    double size = 0;
};

struct Placed
{
    size_t part;
    gp_Trsf at;
    int32_t number; // among all that are placed, left out or not
};

uint8_t Byte(double linear)
{
    // Open CASCADE holds colours linear; files and screens have them as sRGB.
    const double c = linear <= 0.0031308 ? 12.92 * linear : 1.055 * std::pow(linear, 1 / 2.4) - 0.055;
    return static_cast<uint8_t>(std::lround(std::clamp(c, 0.0, 1.0) * 255));
}

bool ColorOf(const XCAFPrs_Style& style, Color& color)
{
    if (!style.IsSetColorSurf()) return false;
    const Quantity_Color& c = style.GetColorSurf();
    color = {Byte(c.Red()), Byte(c.Green()), Byte(c.Blue()), Solidity(style.GetColorSurfRGBA().Alpha())};
    return true;
}

/// What a part is called: by its own name rather than its place's, which is a number more often than not.
std::string NameOf(const XCAFPrs_DocumentNode& node)
{
    for (const TDF_Label& label : {node.RefLabel, node.Label})
    {
        Handle(TDataStd_Name) name;
        if (label.IsNull() || !label.FindAttribute(TDataStd_Name::GetID(), name)) continue;
        const TCollection_ExtendedString& text = name->Get();
        std::string utf8(text.LengthOfCString() + 1, '\0');
        Standard_PCharacter to = utf8.data();
        utf8.resize(text.ToUTF8CString(to));
        utf8.erase(0, utf8.find_first_not_of(' ') == std::string::npos ? utf8.size() : utf8.find_first_not_of(' '));
        if (!utf8.empty()) return utf8;
    }
    return "?";
}

double SizeOf(const TopoDS_Shape& shape)
{
    Bnd_Box box;
    BRepBndLib::AddClose(shape, box);
    return box.IsVoid() ? 0 : std::sqrt(box.SquareExtent());
}

/// The shape's solids, and the shells and faces that are in none.
void Pieces(const TopoDS_Shape& shape, std::vector<TopoDS_Shape>& pieces)
{
    if (shape.ShapeType() > TopAbs_FACE) return;
    if (shape.ShapeType() >= TopAbs_SOLID) pieces.push_back(shape);
    else
        for (TopoDS_Iterator inner(shape); inner.More(); inner.Next()) Pieces(inner.Value(), pieces);
}

/// The pieces, those that share a face, an edge or a vertex together.
std::vector<Body> Bodies(const TopoDS_Shape& shape)
{
    std::vector<TopoDS_Shape> pieces;
    Pieces(shape, pieces);
    std::vector<size_t> group(pieces.size());
    const auto root = [&](size_t i)
    {
        while (group[i] != i) i = group[i] = group[group[i]];
        return i;
    };
    std::unordered_map<const void*, size_t> owner;
    for (size_t i = 0; i < pieces.size(); i++)
    {
        group[i] = i;
        for (const TopAbs_ShapeEnum kind : {TopAbs_FACE, TopAbs_EDGE, TopAbs_VERTEX})
            for (TopExp_Explorer inner(pieces[i], kind); inner.More(); inner.Next())
            {
                const auto [known, isNew] = owner.emplace(inner.Current().TShape().get(), i);
                if (!isNew) group[root(i)] = root(known->second);
            }
    }
    std::vector<std::vector<TopoDS_Shape>> together(pieces.size());
    for (size_t i = 0; i < pieces.size(); i++) together[root(i)].push_back(pieces[i]);
    std::vector<Body> bodies;
    for (const auto& one : together)
    {
        if (one.empty()) continue;
        Body body;
        if (one.size() == 1) body.shape = one[0];
        else
        {
            TopoDS_Compound compound;
            BRep_Builder builder;
            builder.MakeCompound(compound);
            for (const TopoDS_Shape& piece : one) builder.Add(compound, piece);
            body.shape = compound;
        }
        bodies.push_back(std::move(body));
    }
    return bodies;
}

/// The part's faces in their colours: a face's own, or that of the shell, solid or part it is in.
Part ReadPart(const TDF_Label& label, const TopoDS_Shape& shape, const XCAFPrs_Style& inherited)
{
    Part part;
    part.shape = shape;
    std::unordered_map<TopoDS_Shape, Color, TopTools_ShapeMapHasher, TopTools_ShapeMapHasher> colors;
    if (!label.IsNull())
    {
        XCAFPrs_IndexedDataMapOfShapeStyle styles;
        XCAFPrs::CollectStyleSettings(label, TopLoc_Location(), styles);
        // From the smallest kind of shape to the largest: what is said closest to a face holds.
        for (int kind = TopAbs_FACE; kind >= TopAbs_COMPOUND; kind--)
            for (int i = 1; i <= styles.Extent(); i++)
            {
                Color color;
                if (styles.FindKey(i).ShapeType() != kind || !ColorOf(styles.FindFromIndex(i), color)) continue;
                for (TopExp_Explorer faces(styles.FindKey(i), TopAbs_FACE); faces.More(); faces.Next())
                    colors.emplace(faces.Current(), color);
            }
    }
    Color fallback;
    ColorOf(inherited, fallback);
    part.bodies = Bodies(shape);
    for (Body& body : part.bodies)
    {
        for (TopExp_Explorer faces(body.shape, TopAbs_FACE); faces.More(); faces.Next())
        {
            const auto own = colors.find(faces.Current());
            body.surfaces.push_back({TopoDS::Face(faces.Current()), own == colors.end() ? fallback : own->second});
        }
        body.size = SizeOf(body.shape);
    }
    part.size = SizeOf(shape);
    return part;
}

/// Does the work for every body, on every core.
void ForEachBody(std::vector<Part>& parts, double from, double to, const char* what, const std::function<void(Body&)>& work)
{
    std::vector<Body*> bodies;
    for (Part& part : parts)
        for (Body& body : part.bodies) bodies.push_back(&body);
    ForEach(bodies.size(), Cores(), [&](size_t i) { return bodies[i]->surfaces.size(); }, from, to, what, [&](size_t i, size_t)
    {
        // Access violations become exceptions on the thread that asks for it only.
        OSD::SetThreadLocalSignal(OSD_SignalMode_Set, Standard_False);
        try
        {
            work(*bodies[i]);
        }
        catch (const Standard_OutOfMemory&) { throw std::bad_alloc(); }
        catch (const Standard_Failure& ex) { throw std::runtime_error(ex.GetMessageString()); }
    });
}

/// Makes a body as STEP describes it into one that can be meshed: chiefly, it gives every edge its
/// curve on the faces beside it, which STEP files leave out. The faces keep their colours.
void Heal(Body& body)
{
    // The precision the file states is what the reader gave the vertices.
    TopExp_Explorer vertices(body.shape, TopAbs_VERTEX);
    const double precision = vertices.More() ? BRep_Tool::Tolerance(TopoDS::Vertex(vertices.Current())) : Precision::Confusion();
    const Handle(ShapeFix_Shape) fix = new ShapeFix_Shape(body.shape);
    fix->SetPrecision(precision);
    fix->SetMinTolerance(Precision::Confusion());
    fix->SetMaxTolerance(std::max(precision, 1.0));
    fix->Perform();
    std::vector<Surface> healed;
    for (const Surface& surface : body.surfaces)
        for (TopExp_Explorer faces(fix->Context()->Apply(surface.face), TopAbs_FACE); faces.More(); faces.Next())
            healed.push_back({TopoDS::Face(faces.Current()), surface.color});
    body.shape = fix->Shape();
    body.surfaces.swap(healed);
}

/// The edges a draughtsman would draw: not where a surface closes on itself, nor where one runs
/// smoothly into the next, as a fillet does.
void FindEdges(Body& body)
{
    struct Side
    {
        Edge edge;
        bool reversed;
        size_t count;
        bool sharp;
    };
    NCollection_IndexedDataMap<TopoDS_Shape, Side, TopTools_ShapeMapHasher> sides;
    const auto normal = [](const Side& side, int i)
    {
        gp_Dir n = side.edge.mesh->Normal(side.edge.polygon->Node(i));
        n.Transform(side.edge.at);
        return side.reversed ? n.Reversed() : n;
    };
    for (const Surface& surface : body.surfaces)
    {
        TopLoc_Location in;
        const auto& mesh = BRep_Tool::Triangulation(surface.face, in);
        if (mesh.IsNull() || !mesh->NbTriangles()) continue;
        for (TopExp_Explorer edges(surface.face, TopAbs_EDGE); edges.More(); edges.Next())
        {
            const TopoDS_Edge& edge = TopoDS::Edge(edges.Current());
            if (BRep_Tool::Degenerated(edge) || BRep_Tool::IsClosed(edge, surface.face)) continue;
            const auto& polygon = BRep_Tool::PolygonOnTriangulation(edge, mesh, in);
            if (polygon.IsNull() || polygon->NbNodes() < 2) continue;
            const Side side{{mesh, polygon, in.Transformation()}, surface.face.Orientation() == TopAbs_REVERSED, 1, true};
            if (Side* known = sides.ChangeSeek(edge))
            {
                if (known->count++ > 1 || !mesh->HasNormals() || !known->edge.mesh->HasNormals() || known->edge.polygon->NbNodes() != polygon->NbNodes()) continue;
                // Smooth when the faces look the same way at both ends and in the middle.
                known->sharp = false;
                for (const int i : {1, (polygon->NbNodes() + 1) / 2, polygon->NbNodes()})
                    if (normal(*known, i).Dot(normal(side, i)) < 0.996) known->sharp = true;
            }
            else sides.Add(edge, side);
        }
    }
    body.edges.clear();
    for (int i = 1; i <= sides.Extent(); i++)
        if (sides(i).sharp || sides(i).count > 2) body.edges.push_back(sides(i).edge);
}

/// The body's triangles: as fine as its own size asks for, never finer than shows in the whole.
void Mesh(Body& body, double finest, double angle)
{
    body.triangles = 0;
    if (!(body.size > 0)) return;
    BRepMesh_IncrementalMesh(body.shape, std::max(body.size * 0.002, finest), Standard_False, angle, Standard_False);
    for (const Surface& surface : body.surfaces)
    {
        TopLoc_Location at;
        const auto& mesh = BRep_Tool::Triangulation(surface.face, at);
        if (mesh.IsNull()) continue;
        body.triangles += mesh->NbTriangles();
        BRepLib_ToolTriangulatedShape::ComputeNormals(surface.face, mesh);
    }
    FindEdges(body);
}

size_t Total(std::vector<Part>& parts, const std::vector<Placed>& placed)
{
    for (Part& part : parts)
    {
        part.triangles = 0;
        for (const Body& body : part.bodies) part.triangles += body.triangles;
    }
    size_t total = 0;
    for (const Placed& p : placed) total += parts[p.part].triangles;
    return total;
}

/// The surfaces and edges where they are placed, Y up.
Point Up(const gp_Pnt& p) { return {p.X(), p.Z(), -p.Y()}; }

/// One face: its points, their normals and its triangles. False when it has none.
bool Draw(Batches& batches, const Surface& surface, const gp_Trsf& placement)
{
    TopLoc_Location in;
    const auto& mesh = BRep_Tool::Triangulation(surface.face, in);
    if (mesh.IsNull() || !mesh->NbTriangles()) return false;
    const gp_Trsf at = placement * in.Transformation();
    const bool reversed = surface.face.Orientation() == TopAbs_REVERSED, mirrored = at.IsNegative();
    batches.Begin(mesh->NbNodes(), surface.color.a < 255);
    for (int i = 1; i <= mesh->NbNodes(); i++)
    {
        gp_Dir normal = mesh->HasNormals() ? mesh->Normal(i) : gp_Dir(0, 0, 1);
        normal.Transform(at);
        if (reversed) normal.Reverse();
        batches.Add(Up(mesh->Node(i).Transformed(at)), {normal.X(), normal.Z(), -normal.Y()}, surface.color);
    }
    for (int i = 1; i <= mesh->NbTriangles(); i++)
    {
        int p, q, r;
        mesh->Triangle(i).Get(p, q, r);
        if (reversed != mirrored) std::swap(q, r);
        for (const int corner : {p, q, r}) batches.Corner(corner - 1);
    }
    return true;
}

void Draw(Batches& batches, const Edge& edge, const gp_Trsf& placement)
{
    const gp_Trsf at = placement * edge.at;
    const auto& nodes = edge.polygon->Nodes();
    Point last = Up(edge.mesh->Node(nodes.First()).Transformed(at));
    for (int i = nodes.Lower() + 1; i <= nodes.Upper(); i++)
    {
        const Point next = Up(edge.mesh->Node(nodes(i)).Transformed(at));
        batches.Line(last, next);
        last = next;
    }
}

std::string Utf8(const std::wstring& text)
{
    std::string out(WideCharToMultiByte(CP_UTF8, 0, text.data(), static_cast<int>(text.size()), nullptr, 0, nullptr, nullptr), '\0');
    WideCharToMultiByte(CP_UTF8, 0, text.data(), static_cast<int>(text.size()), out.data(), static_cast<int>(out.size()), nullptr, nullptr);
    return out;
}

void Run(const std::wstring& path, const std::wstring& extension)
{
    const std::string file = Utf8(path);

    std::vector<Part> parts;
    std::vector<Placed> placed;
    bool heal = false;
    Tree tree;
    uint32_t unread = 0;
    Handle(TDocStd_Document) document = new TDocStd_Document("BinXCAF");
    if (extension == L"brep")
    {
        TopoDS_Shape shape;
        if (!BRepTools::Read(shape, file.c_str(), BRep_Builder()) || shape.IsNull()) Fail(NotReadable);
        parts.push_back(ReadPart(TDF_Label(), shape, XCAFPrs_Style()));
        placed.push_back({0, gp_Trsf(), 0});
        tree.Add(file.substr(file.find_last_of("\\/") + 1), Tree::None, 0);
    }
    else
    {
        Handle(Indicator) progress = new Indicator(Loaded, Built);
        bool read;
        if (extension == L"igs" || extension == L"iges")
        {
            IGESCAFControl_Reader reader;
            reader.SetColorMode(true);
            reader.SetNameMode(true);
            reader.SetLayerMode(false);
            if (reader.ReadFile(file.c_str()) != IFSelect_RetDone) Fail(NotReadable);
            Report(Loaded);
            read = reader.Transfer(document, progress->Start());
        }
        else
        {
            // Only what is shown: no layers, dimensions, notes or stored views.
            // Never deleted: taking the file's millions of entities apart is time for nothing.
            auto& reader = *new STEPCAFControl_Reader();
            reader.SetColorMode(true);
            reader.SetNameMode(true);
            reader.SetLayerMode(false);
            reader.SetPropsMode(false);
            reader.SetMetaMode(false);
            reader.SetGDTMode(false);
            reader.SetMatMode(false);
            reader.SetViewMode(false);
            {
                Source source(path, Scanned);
                if (!source.IsOpen()) Fail(NotReadable);
                std::istream stream(&source);
                const Estimate estimate(Scanned, Loaded);
                if (reader.ReadStream(file.c_str(), stream) != IFSelect_RetDone) Fail(NotReadable);
            }
            Trace("File read");
            Report(Loaded);
            // The reader heals one shape after another, which is nearly all of its time. That is
            // done below, on every core. (Said here: before the file is read it is not heard.)
            reader.SetShapeProcessFlags(ShapeProcess::OperationsFlags());
            heal = true;
            read = reader.Transfer(document, progress->Start());
            // An assembly may keep its parts in files beside it. Those that are not there are missed.
            for (NCollection_DataMap<TCollection_AsciiString, Handle(STEPCAFControl_ExternFile)>::Iterator file(reader.ExternFiles()); file.More(); file.Next())
                if (file.Value().IsNull() || file.Value()->GetLoadStatus() != IFSelect_RetDone) unread++;
        }
        if (!read) Fail(NotReadable);
        Trace("Shapes built");

        // A part is known by its shape and the colour it is given where it is placed.
        struct Known { TopoDS_Shape shape; Color color; size_t part; };
        std::unordered_multimap<const void*, Known> known;
        std::vector<int32_t> inside; // the assemblies we are in, outermost first
        for (XCAFPrs_DocumentExplorer nodes(document, XCAFPrs_DocumentExplorerFlags_None); nodes.More(); nodes.Next())
        {
            const XCAFPrs_DocumentNode& node = nodes.Current();
            inside.resize(std::min<size_t>(inside.size(), nodes.CurrentDepth()));
            const int32_t parent = inside.empty() ? Tree::None : inside.back();
            if (node.IsAssembly)
            {
                inside.push_back(tree.Add(NameOf(node), parent));
                continue;
            }
            const TopoDS_Shape shape = XCAFDoc_ShapeTool::GetShape(node.RefLabel);
            if (shape.IsNull() || !node.Style.IsVisible()) continue;
            Color color;
            ColorOf(node.Style, color);
            size_t index = parts.size();
            const auto same = known.equal_range(shape.TShape().get());
            for (auto it = same.first; it != same.second; ++it)
                if (it->second.shape.IsEqual(shape) && it->second.color == color)
                    index = it->second.part;
            if (index == parts.size())
            {
                parts.push_back(ReadPart(node.RefLabel, shape, node.Style));
                known.emplace(shape.TShape().get(), Known{shape, color, index});
            }
            const auto number = static_cast<int32_t>(placed.size());
            tree.Add(NameOf(node), parent, number);
            placed.push_back({index, node.Location.Transformation(), number});
        }
    }
    Trace("Parts found");

    double whole = 0;
    {
        Bnd_Box box;
        for (const Placed& p : placed)
        {
            Bnd_Box one;
            BRepBndLib::AddClose(parts[p.part].shape, one);
            if (!one.IsVoid()) box.Add(one.Transformed(p.at));
        }
        if (!box.IsVoid()) whole = std::sqrt(box.SquareExtent());
    }
    // Its messages are loaded once, by whoever is first: not by all the threads at the same time.
    ShapeExtend::Init();
    ForEachBody(parts, Built, Meshed, "meshed", [&](Body& body)
    {
        if (heal) Heal(body);
        Mesh(body, whole * 0.00002, 0.35);
    });
    size_t total = Total(parts, placed);
    Trace("Meshed");
    if (total > MostTriangles)
    {
        // Too much to draw: once more, coarser.
        std::cerr << total << " triangles: meshed again, coarser\n";
        ForEachBody(parts, Built, Meshed, "meshed again", [&](Body& body)
        {
            BRepTools::Clean(body.shape);
            Mesh(body, whole * 0.0005, 0.8);
        });
        total = Total(parts, placed);
        Trace("Meshed again");
    }
    // Still too much: the largest parts are what the model is recognised by. The rest is counted.
    uint32_t leftOut = 0;
    if (total > MostTriangles)
    {
        std::stable_sort(placed.begin(), placed.end(), [&](const Placed& a, const Placed& b) { return parts[a.part].size > parts[b.part].size; });
        size_t kept = 0;
        std::vector<Placed> fits;
        for (const Placed& p : placed)
            if (kept + parts[p.part].triangles <= MostTriangles)
            {
                kept += parts[p.part].triangles;
                fits.push_back(p);
            }
            else leftOut++;
        placed.swap(fits);
    }

    Batches batches;
    uint32_t bare = 0;
    for (const Placed& p : placed)
        for (const Body& body : parts[p.part].bodies)
        {
            batches.Part(p.number);
            if (!body.triangles && !body.surfaces.empty()) unread++;
            for (const Surface& surface : body.surfaces) bare += !Draw(batches, surface, p.at);
            for (const Edge& edge : body.edges) Draw(batches, edge, p.at);
        }
    batches.Flush();
    if (!batches.TriangleCount()) Fail(NothingToDraw);
    std::vector<bool> drawn(placed.size() + leftOut);
    for (const Placed& p : placed) drawn[p.number] = true;
    tree.Send([&](int32_t part) { return drawn[part]; });
    // Open CASCADE makes millimetres of whatever a file is in.
    SendDone(batches.TriangleCount(), placed.size(), unread, leftOut, 1);
    Trace("Sent");
    std::cerr << parts.size() << " parts placed " << placed.size() << " times, " << batches.TriangleCount() << " triangles, " << bare << " faces without, "
              << unread << " bodies or files unread, " << leftOut << " parts left out\n";
}
} // namespace

void ReadCad(const std::wstring& path, const std::wstring& extension)
{
    // It need not say all it thinks of a file.
    Message::DefaultMessenger()->ChangePrinters().Clear();
    // Access violations and the like inside it become exceptions.
    OSD::SetSignal(Standard_False);
    try
    {
        Run(path, extension);
    }
    catch (const Standard_OutOfMemory&) { Fail(OutOfMemory); }
    catch (const Standard_Failure& ex)
    {
        std::cerr << ex.DynamicType()->Name() << ": " << ex.GetMessageString() << "\n";
        Fail(NotReadable);
    }
}
