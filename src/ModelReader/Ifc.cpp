// IFC files, with web-ifc: the engine browsers use for them, here as 64-bit native code on every core.
//
// IFC geometry is triangles more often than not, made by whatever program wrote the file: loose,
// flat-shaded and at times far finer than anyone sees. So each mesh is put together again, given
// smooth normals where it is round and lines where it is not, and - only when the whole model is more
// than can be drawn - made of fewer triangles, by no more than does not show.

#include "Output.h"

#include <algorithm>
#include <cctype>
#include <cmath>
#include <iostream>
#include <memory>
#include <mutex>
#include <numeric>
#include <unordered_map>

#include <meshoptimizer.h>
#include <spdlog/spdlog.h>
#include <web-ifc/geometry/IfcGeometryProcessor.h>
#include <web-ifc/parsing/IfcLoader.h>
#include <web-ifc/schema/IfcSchemaManager.h>
#include <web-ifc/schema/ifc-schema.h>

namespace
{
using glm::dvec3;
using glm::vec3;

// How the time divides: at these shares of it the file is in memory, its shapes are made and its
// triangles put in order.
constexpr double Loaded = 0.45, Shaped = 0.75, Ordered = 0.95;

/// Faces that meet at less than this look like one round surface; at more, there is an edge.
const float Crease = std::cos(glm::radians(32.0f));

/// One shape, however often it is placed.
struct Shape
{
    // As the engine gives it, points put together.
    std::vector<vec3> points;
    std::vector<uint32_t> corners;
    float size = 0;
    double scale = 0; // the largest it is placed at

    // As it is drawn.
    std::vector<uint32_t> drawnCorners;
    std::vector<uint32_t> drawnPoints; // a point of `points`, once for each normal it has
    std::vector<vec3> normals;
    std::vector<uint32_t> edges;
};

struct Placed
{
    Shape* shape;
    glm::dmat4 at;
    Color color;
    size_t element;
};

uint64_t Hash(const void* data, size_t length, uint64_t hash)
{
    // FNV-1a, eight bytes at a time.
    const auto* bytes = static_cast<const uint8_t*>(data);
    for (; length >= 8; bytes += 8, length -= 8)
    {
        uint64_t word;
        memcpy(&word, bytes, 8);
        hash = (hash ^ word) * 1099511628211ull;
        hash ^= hash >> 32;
    }
    for (; length; bytes++, length--) hash = (hash ^ *bytes) * 1099511628211ull;
    return hash;
}

/// The engine's points one by one, equal ones as one.
std::unique_ptr<Shape> Take(const webifc::geometry::IfcGeometry& geometry)
{
    auto shape = std::make_unique<Shape>();
    const size_t count = geometry.vertexData.size() / 6;
    vec3 low(FLT_MAX), high(-FLT_MAX);
    std::vector<vec3> loose(count);
    for (size_t i = 0; i < count; i++)
    {
        const double* p = &geometry.vertexData[i * 6];
        loose[i] = vec3(p[0], p[1], p[2]);
        low = glm::min(low, loose[i]);
        high = glm::max(high, loose[i]);
    }
    if (!count) return shape;
    shape->size = glm::length(high - low);
    // Points a millionth of the shape apart are the same one, written twice.
    const float grid = shape->size > 0 ? 1e6f / shape->size : 0;
    std::vector<glm::ivec3> keys(count);
    for (size_t i = 0; i < count; i++) keys[i] = glm::ivec3(glm::round((loose[i] - low) * grid));
    std::vector<uint32_t> known(count);
    const size_t distinct = meshopt_generateVertexRemap(known.data(), nullptr, count, keys.data(), count, sizeof(glm::ivec3));
    shape->points.resize(distinct);
    for (size_t i = 0; i < count; i++) shape->points[known[i]] = loose[i];
    shape->corners.reserve(geometry.indexData.size());
    for (size_t i = 0; i + 2 < geometry.indexData.size(); i += 3)
    {
        if (geometry.indexData[i] >= count || geometry.indexData[i + 1] >= count || geometry.indexData[i + 2] >= count) continue;
        const uint32_t a = known[geometry.indexData[i]], b = known[geometry.indexData[i + 1]], c = known[geometry.indexData[i + 2]];
        if (a != b && b != c && c != a) shape->corners.insert(shape->corners.end(), {a, b, c});
    }
    return shape;
}

/// Fewer triangles, none of them further from the shape than `error`. Where the shape is open it
/// stays as it is: programs cut large meshes in pieces, and those have to fit.
void Simplify(Shape& shape, double error)
{
    std::vector<uint32_t> fewer(shape.corners.size());
    fewer.resize(meshopt_simplify(fewer.data(), shape.corners.data(), shape.corners.size(), &shape.points[0].x, shape.points.size(), sizeof(vec3),
                                  0, static_cast<float>(error / shape.scale), meshopt_SimplifyLockBorder | meshopt_SimplifyErrorAbsolute | meshopt_SimplifyPrune, nullptr));
    shape.corners.swap(fewer);
}

/// Normals, one for each side of an edge, and the edges themselves.
void Finish(Shape& shape)
{
    const auto& corners = shape.corners;
    const size_t faces = corners.size() / 3;
    std::vector<vec3> across(faces), unit(faces);
    for (size_t f = 0; f < faces; f++)
    {
        const vec3 a = shape.points[corners[f * 3]], b = shape.points[corners[f * 3 + 1]], c = shape.points[corners[f * 3 + 2]];
        across[f] = glm::cross(b - a, c - a);
        const float size = glm::length(across[f]);
        unit[f] = size > 0 ? across[f] / size : vec3(0);
    }

    // The faces round each point.
    std::vector<uint32_t> start(shape.points.size() + 1), around(corners.size());
    for (const uint32_t p : corners) start[p + 1]++;
    std::partial_sum(start.begin(), start.end(), start.begin());
    {
        std::vector<uint32_t> at(start.begin(), start.end() - 1);
        for (size_t i = 0; i < corners.size(); i++) around[at[corners[i]]++] = static_cast<uint32_t>(i);
    }

    shape.drawnCorners.resize(corners.size());
    shape.drawnPoints.clear();
    shape.normals.clear();
    for (uint32_t p = 0; p < shape.points.size(); p++)
    {
        const size_t first = shape.drawnPoints.size();
        for (uint32_t i = start[p]; i < start[p + 1]; i++)
        {
            const uint32_t face = around[i] / 3;
            // Where a thousand faces meet in a point it is a flat fan or not worth the time.
            vec3 sum = across[face];
            if (start[p + 1] - start[p] <= 256)
            {
                sum = vec3(0);
                for (uint32_t j = start[p]; j < start[p + 1]; j++)
                    if (glm::dot(unit[face], unit[around[j] / 3]) > Crease) sum += across[around[j] / 3];
            }
            const float size = glm::length(sum);
            const vec3 normal = size > 0 ? sum / size : vec3(0, 1, 0);
            size_t same = first;
            while (same < shape.normals.size() && glm::dot(shape.normals[same], normal) < 0.9998f) same++;
            if (same == shape.normals.size())
            {
                shape.normals.push_back(normal);
                shape.drawnPoints.push_back(p);
            }
            shape.drawnCorners[around[i]] = static_cast<uint32_t>(same);
        }
    }

    // Each side of each face, those of the same two points next to each other.
    std::vector<std::pair<uint64_t, uint32_t>> sides;
    sides.reserve(corners.size());
    for (size_t f = 0; f < faces; f++)
        for (int i = 0; i < 3; i++)
        {
            const uint64_t a = corners[f * 3 + i], b = corners[f * 3 + (i + 1) % 3];
            sides.emplace_back(std::min(a, b) << 32 | std::max(a, b), static_cast<uint32_t>(f));
        }
    std::sort(sides.begin(), sides.end());
    shape.edges.clear();
    for (size_t i = 0, end; i < sides.size(); i = end)
    {
        for (end = i + 1; end < sides.size() && sides[end].first == sides[i].first;) end++;
        if (end - i == 2 && glm::dot(unit[sides[i].second], unit[sides[i + 1].second]) > Crease) continue;
        shape.edges.push_back(static_cast<uint32_t>(sides[i].first >> 32));
        shape.edges.push_back(static_cast<uint32_t>(sides[i].first));
    }
}

size_t Total(const std::vector<Placed>& placed)
{
    size_t total = 0;
    for (const Placed& p : placed) total += p.shape->corners.size() / 3;
    return total;
}

/// The elements in the storeys, buildings and assemblies the file has them in.
void SendStructure(webifc::parsing::IfcLoader& loader, const webifc::schema::IfcSchemaManager& schema, const std::vector<uint32_t>& elements, const std::vector<bool>& drawn)
{
    using namespace webifc;
    std::unordered_map<uint32_t, uint32_t> parentOf;
    std::unordered_map<uint32_t, std::vector<uint32_t>> inside;
    std::vector<uint32_t> outermost;
    const auto relate = [&](uint32_t type, uint32_t one, uint32_t many)
    {
        for (const uint32_t line : loader.GetExpressIDsWithType(type))
        {
            loader.MoveToArgumentOffset(line, one);
            const uint32_t parent = loader.GetRefArgument();
            loader.MoveToArgumentOffset(line, many);
            for (const uint32_t at : loader.GetSetArgument())
            {
                const uint32_t child = loader.GetRefArgument(at);
                if (child != parent && parentOf.emplace(child, parent).second) inside[parent].push_back(child);
            }
        }
    };
    relate(schema::IFCRELAGGREGATES, 4, 5);
    relate(schema::IFCRELCONTAINEDINSPATIALSTRUCTURE, 5, 4);
    relate(schema::IFCRELNESTS, 4, 5);
    std::unordered_map<uint32_t, int32_t> partOf;
    for (size_t i = 0; i < elements.size(); i++) partOf.emplace(elements[i], static_cast<int32_t>(i));
    for (const auto& [parent, children] : inside)
        if (!parentOf.contains(parent)) outermost.push_back(parent);
    std::sort(outermost.begin(), outermost.end());

    const auto name = [&](uint32_t id)
    {
        // The name, or what it is an example of, or at least what kind of thing it is.
        for (const uint32_t argument : {2u, 4u})
        {
            if (!loader.IsValidExpressID(id)) break;
            loader.MoveToArgumentOffset(id, argument);
            if (loader.GetTokenType() != parsing::IfcTokenType::STRING) continue;
            loader.StepBack();
            std::string text = loader.GetDecodedStringArgument();
            if (text.find_first_not_of(' ') != std::string::npos) return text;
        }
        std::string type = schema.IfcTypeCodeToType(loader.GetLineType(id));
        if (type.starts_with("IFC")) type.erase(0, 3);
        for (size_t i = 1; i < type.size(); i++) type[i] = static_cast<char>(std::tolower(static_cast<unsigned char>(type[i])));
        return type;
    };
    Tree tree;
    std::unordered_map<uint32_t, bool> seen;
    // With a list of what is left rather than itself: a file can be as deep as it likes, or go in rings.
    std::vector<std::pair<uint32_t, int32_t>> left;
    const auto take = [&](uint32_t root)
    {
        left.push_back({root, Tree::None});
        while (!left.empty())
        {
            const auto [id, parent] = left.back();
            left.pop_back();
            if (!seen.emplace(id, true).second) continue;
            const auto part = partOf.find(id);
            const auto children = inside.find(id);
            const int32_t node = tree.Add(name(id), parent, part == partOf.end() ? Tree::None : part->second);
            if (children != inside.end())
                for (auto child = children->second.rbegin(); child != children->second.rend(); ++child) left.push_back({*child, node});
        }
    };
    for (const uint32_t root : outermost) take(root);
    for (const uint32_t element : elements)
        if (!seen.contains(element)) take(element);
    tree.Send([&](int32_t part) { return drawn[part]; });
}

double ScaleOf(const glm::dmat4& at)
{
    return std::max({glm::length(dvec3(at[0])), glm::length(dvec3(at[1])), glm::length(dvec3(at[2]))});
}
} // namespace

void ReadIfc(const std::wstring& path)
{
    using namespace webifc;
    spdlog::set_level(spdlog::level::off);

    // None of these is ever deleted: the program ends when it is done, and Windows is quicker at it.
    auto& schema = *new schema::IfcSchemaManager();
    auto& source = *new Source(path, Loaded);
    if (!source.IsOpen()) Fail(NotReadable);
    // The engine counts a file's bytes in 32 bits.
    if (source.Length() > 0xFFFFFFFFll)
    {
        std::cerr << "An IFC file of more than 4 GB\n";
        Fail(NotReadable);
    }
    // Everything stays in memory, so that the copies the workers have can all read it.
    auto& loader = *new parsing::IfcLoader(64u << 20, 1ull << 40, 10000, schema);
    if (!loader.LoadFile([&](char* to, size_t at, size_t length) { return static_cast<uint32_t>(source.Read(to, static_cast<long long>(at), length)); })) Fail(NotReadable);
    Trace("File read");

    std::vector<uint32_t> elements;
    for (const uint32_t type : schema.GetIfcElementList())
        if (type != schema::IFCOPENINGELEMENT && type != schema::IFCSPACE && type != schema::IFCOPENINGSTANDARDCASE)
            for (const uint32_t id : loader.GetExpressIDsWithType(type)) elements.push_back(id);
    if (elements.empty()) Fail(loader.GetMaxExpressId() ? NothingToDraw : NotReadable);

    // A worker has an index of the file's lines of its own, some 40 bytes a line, and a table of what
    // belongs to what, which it makes before its first element. That takes longer than reading
    // triangles does, so only cutting openings and the like is worth many of them.
    size_t cuts = 0;
    for (const uint32_t type : {schema::IFCRELVOIDSELEMENT, schema::IFCBOOLEANRESULT, schema::IFCBOOLEANCLIPPINGRESULT, schema::IFCADVANCEDBREP})
        cuts += loader.GetExpressIDsWithType(type).size();
    const size_t lines = std::max<size_t>(loader.GetMaxExpressId(), 1);
    const size_t workers = std::clamp<size_t>((size_t(4) << 30) / (lines * 40), 1, std::min({Cores(), elements.size(), size_t(cuts > 500 ? 16 : 6)}));
    std::vector<parsing::IfcLoader*> loaders(workers, &loader);
    for (size_t i = 1; i < workers; i++) loaders[i] = loader.Clone();
    std::vector<std::unique_ptr<geometry::IfcGeometryProcessor>> processors(workers);

    std::mutex gate;
    std::unordered_map<uint64_t, std::unique_ptr<Shape>> shapes;
    std::vector<Placed> placed;
    std::atomic<uint32_t> unread = 0;
    ForEach(elements.size(), workers, [](size_t) { return size_t(1); }, Loaded, Shaped, "read", [&](size_t i, size_t me)
    {
        if (!processors[me])
            processors[me].reset(new geometry::IfcGeometryProcessor(*loaders[me], schema, 24, false, 1e-4, 1e-4, 1e-4, 1e-10, 1e-4, 1, 150, false));
        geometry::IfcGeometryProcessor& processor = *processors[me];
        try
        {
            const geometry::IfcFlatMesh mesh = processor.GetFlatMesh(elements[i]);
            for (const geometry::IfcPlacedGeometry& one : mesh.geometries)
            {
                if (one.geomType != geometry::GEOM_TRIANGLES) continue;
                const geometry::IfcGeometry& geometry = processor.GetGeometry(one.geometryExpressID);
                if (geometry.indexData.size() < 3) continue;
                // Not by its number: an opening may have been cut out of it for this element alone.
                uint64_t key = Hash(geometry.vertexData.data(), geometry.vertexData.size() * sizeof(double), 14695981039346656037ull);
                key = Hash(geometry.indexData.data(), geometry.indexData.size() * sizeof(uint32_t), key);
                Shape* shape = nullptr;
                {
                    const std::lock_guard<std::mutex> lock(gate);
                    if (const auto known = shapes.find(key); known != shapes.end()) shape = known->second.get();
                }
                if (!shape)
                {
                    auto made = Take(geometry);
                    const std::lock_guard<std::mutex> lock(gate);
                    shape = shapes.try_emplace(key, std::move(made)).first->second.get();
                }
                if (shape->corners.empty()) continue;
                const auto byte = [](double c) { return static_cast<uint8_t>(std::lround(std::clamp(c, 0.0, 1.0) * 255)); };
                const std::lock_guard<std::mutex> lock(gate);
                shape->scale = std::max(shape->scale, ScaleOf(one.transformation));
                placed.push_back({shape, one.transformation, {byte(one.color.x), byte(one.color.y), byte(one.color.z), Solidity(one.color.w)}, i});
            }
        }
        catch (const std::bad_alloc&) { throw; }
        catch (...)
        {
            unread++;
            processor.Clear(true);
            throw;
        }
        processor.Clear(true);
    });
    if (placed.empty()) Fail(NothingToDraw);
    // The workers leave them in whatever order they were done.
    std::stable_sort(placed.begin(), placed.end(), [](const Placed& a, const Placed& b) { return a.element < b.element; });
    Trace("Shapes made");

    // The size of it all, by the shapes' boxes.
    dvec3 low(DBL_MAX), high(-DBL_MAX);
    std::vector<Shape*> used;
    for (auto& [key, shape] : shapes)
        if (shape->scale > 0) used.push_back(shape.get());
    std::unordered_map<const Shape*, std::pair<vec3, vec3>> boxes;
    for (const Shape* shape : used)
    {
        vec3 a(FLT_MAX), b(-FLT_MAX);
        for (const vec3& p : shape->points)
        {
            a = glm::min(a, p);
            b = glm::max(b, p);
        }
        boxes[shape] = {a, b};
    }
    for (const Placed& p : placed)
    {
        const auto& [a, b] = boxes[p.shape];
        for (int i = 0; i < 8; i++)
        {
            const dvec3 corner = p.at * glm::dvec4(i & 1 ? b.x : a.x, i & 2 ? b.y : a.y, i & 4 ? b.z : a.z, 1);
            low = glm::min(low, corner);
            high = glm::max(high, corner);
        }
    }
    const double whole = glm::length(high - low);

    // Only as coarse as it takes. The first steps are for a plant of a hundred metres under a
    // millimetre; the last is a pixel with the whole model in view.
    const size_t before = Total(placed);
    size_t total = before;
    const auto weight = [&](size_t i) { return used[i]->corners.size(); };
    double from = Shaped;
    for (double error = 1e-6; total > MostTriangles && error < 1.1e-3; error *= 1.6)
    {
        const double to = from + (Ordered - from) * 0.2;
        ForEach(used.size(), Cores(), weight, from, to, "simplified", [&](size_t i, size_t) { if (!used[i]->corners.empty()) Simplify(*used[i], whole * error); });
        from = to;
        total = Total(placed);
        Trace(std::to_string(before) + " triangles are " + std::to_string(total) + " within " + std::to_string(whole * error * 1000) + " mm");
    }
    // Still too much: the largest parts are what the model is recognised by. The rest is counted.
    uint32_t leftOut = 0;
    if (total > MostTriangles)
    {
        const auto size = [](const Placed& p) { return p.shape->size * ScaleOf(p.at); };
        std::stable_sort(placed.begin(), placed.end(), [&](const Placed& a, const Placed& b) { return size(a) > size(b); });
        size_t kept = 0;
        std::vector<Placed> fits;
        for (const Placed& p : placed)
            if (kept + p.shape->corners.size() / 3 <= MostTriangles)
            {
                kept += p.shape->corners.size() / 3;
                fits.push_back(p);
            }
            else leftOut++;
        placed.swap(fits);
    }
    ForEach(used.size(), Cores(), weight, from, Ordered, "finished", [&](size_t i, size_t) { Finish(*used[i]); });
    Trace("Finished");

    Batches batches;
    for (const Placed& p : placed)
    {
        const Shape& shape = *p.shape;
        const glm::dmat3 turn(p.at);
        // For normals under any scaling. A mirrored one has its corners the other way round already.
        const glm::dmat3 tilt = glm::transpose(glm::inverse(turn)) * (glm::determinant(turn) < 0 ? -1.0 : 1.0);
        const auto point = [&](uint32_t i)
        {
            const dvec3 at = p.at * glm::dvec4(dvec3(shape.points[i]), 1);
            return Point{at.x, at.y, at.z};
        };
        batches.Part(p.element);
        batches.Begin(shape.drawnPoints.size(), p.color.a < 255);
        for (size_t i = 0; i < shape.drawnPoints.size(); i++)
        {
            const dvec3 normal = tilt * dvec3(shape.normals[i]);
            batches.Add(point(shape.drawnPoints[i]), {normal.x, normal.y, normal.z}, p.color);
        }
        for (const uint32_t corner : shape.drawnCorners) batches.Corner(corner);
        for (size_t i = 0; i < shape.edges.size(); i += 2) batches.Line(point(shape.edges[i]), point(shape.edges[i + 1]));
    }
    batches.Flush();
    if (!batches.TriangleCount()) Fail(NothingToDraw);
    std::vector<bool> drawn(elements.size());
    for (const Placed& p : placed)
        if (!p.shape->drawnCorners.empty()) drawn[p.element] = true;
    try
    {
        SendStructure(loader, schema, elements, drawn);
    }
    catch (const std::bad_alloc&) { throw; }
    catch (const std::exception& ex) { std::cerr << "No structure: " << ex.what() << "\n"; }
    // The engine makes metres of whatever a file is in.
    SendDone(batches.TriangleCount(), placed.size(), unread, leftOut, 1000);
    Trace("Sent");
    std::cerr << elements.size() << " elements, " << used.size() << " shapes placed " << placed.size() << " times, " << batches.TriangleCount() << " triangles, "
              << unread << " elements unread, " << leftOut << " shapes left out, " << workers << " workers\n";
}
