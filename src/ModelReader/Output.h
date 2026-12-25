// What both readers share: what is told to EasyPDF, and the work on every core.

#pragma once

// Before Open CASCADE, whose headers ask for a windows.h without its text functions.
#define NOMINMAX
#include <windows.h>

#include <atomic>
#include <cstdint>
#include <cstdio>
#include <functional>
#include <initializer_list>
#include <streambuf>
#include <string>
#include <vector>

constexpr uint32_t Progress = 1, Triangles = 2, Done = 3, Failed = 4, Lines = 5, Structure = 6;
constexpr uint32_t NotReadable = 1, NothingToDraw = 2, OutOfMemory = 3;

// About 30 bytes each, in the graphics card's memory and once more in the viewer's.
constexpr size_t MostTriangles = 8000000;

struct Piece
{
    const void* data;
    size_t length;
};

/// Takes standard output for the messages alone: what a library prints goes to the log. False when it cannot.
bool OpenOutput();
void Send(uint32_t kind, std::initializer_list<Piece> pieces);
/// unit: how many millimetres one of the points' is.
void SendDone(uint32_t triangles, size_t placed, uint32_t unread, uint32_t leftOut, uint32_t unit);
[[noreturn]] void Fail(uint32_t reason);

/// How far it has come, from 0 to 1. Never goes back.
void Report(double share);
uint32_t Reported();

/// A line in the log with the time since the start.
void Trace(const std::string& stage);

/// Does the work for each of so many things on every core, the heaviest first so that none is left to
/// wait for. The work gets the thing and the worker it is done by. One that cannot be done is logged
/// and left; running out of memory ends it all.
void ForEach(size_t count, size_t workers, const std::function<size_t(size_t)>& weight, double from, double to, const char* what,
             const std::function<void(size_t, size_t)>& work);
size_t Cores();

/// The file, telling how far into it the reader is as a stretch of the progress from nothing.
class Source : public std::streambuf
{
public:
    Source(const std::wstring& path, double to);
    ~Source() override;
    bool IsOpen() const { return _file && _length > 0; }
    long long Length() const { return _length; }

    /// Bytes from anywhere in the file.
    size_t Read(char* to, long long at, size_t length);

protected:
    int_type underflow() override;

private:
    FILE* _file;
    double _to;
    std::vector<char> _buffer;
    long long _length = 0, _at = 0;
};

struct Color
{
    uint8_t r = 150, g = 184, b = 209, a = 255;
    bool operator==(const Color&) const = default;
};

/// How solid a colour is, 0 to 1 in the file. What is all but solid is; what is all but invisible is
/// shown faintly, as programs that write files do not agree on which end is which.
uint8_t Solidity(double alpha);

struct Point
{
    double x, y, z;
};

/// What the model is made of, as the file has it: assemblies in assemblies, down to the parts.
class Tree
{
public:
    static constexpr int32_t None = -1;

    /// Something in `parent`, which was added before it. A part has the number its triangles are sent with.
    int32_t Add(std::string name, int32_t parent, int32_t part = None);

    /// Sends all that has something drawn in it. What is not drawn itself, a building or a frame's place,
    /// is no part then.
    void Send(const std::function<bool(int32_t)>& drawn) const;

private:
    struct Node
    {
        std::string name;
        int32_t parent, part;
    };
    std::vector<Node> _nodes;
};

/// Gathers what is drawn into messages large enough to be worth sending. Everything is Y up. What can
/// be seen through is never in one message with what cannot: it is drawn after it.
class Batches
{
public:
    /// Whose all that follows is: the parts are counted from 0.
    void Part(size_t part) { _part = static_cast<uint32_t>(part); }

    /// Room for a piece of surface of so many points. Its corners count from the first of them.
    void Begin(size_t points, bool seeThrough);
    void Add(const Point& point, const Point& normal, Color color);
    void Corner(uint32_t point)
    {
        Mark(_now->parts, _now->indices.size());
        _now->indices.push_back(_now->first + point);
    }
    void Line(const Point& from, const Point& to);
    void Flush();

    uint32_t TriangleCount() const { return static_cast<uint32_t>(_sent + (_solid.indices.size() + _clear.indices.size()) / 3); }

private:
    /// A part's number and where in the message it starts, for each part in it.
    using Starts = std::vector<uint32_t>;

    struct Batch
    {
        Starts parts;
        std::vector<float> xyz;
        std::vector<uint32_t> indices;
        std::vector<int16_t> normals;
        std::vector<uint8_t> rgba;
        uint32_t first = 0;
    };

    void Mark(Starts& parts, size_t at) const
    {
        if (parts.empty() || parts[parts.size() - 2] != _part) parts.insert(parts.end(), {_part, static_cast<uint32_t>(at)});
    }
    void Put(std::vector<float>& to, const Point& p);
    void FlushTriangles(Batch& batch);
    void FlushLines();

    Batch _solid, _clear;
    Batch* _now = &_solid;
    std::vector<float> _lines;
    Starts _lineParts;
    uint32_t _part = 0;
    size_t _sent = 0;
    bool _hasOrigin = false;
    Point _origin{};
};

/// STEP, IGES and BREP, with Open CASCADE. Anything it cannot read ends in Fail or an exception.
void ReadCad(const std::wstring& path, const std::wstring& extension);

/// IFC, with web-ifc.
void ReadIfc(const std::wstring& path);
