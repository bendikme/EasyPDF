#include "Output.h"

#include <fcntl.h>
#include <io.h>
#include <share.h>

#include <algorithm>
#include <cmath>
#include <exception>
#include <iostream>
#include <mutex>
#include <new>
#include <numeric>
#include <thread>

namespace
{
std::mutex writing;
FILE* output = nullptr;
std::atomic<uint32_t> last = 0;

constexpr size_t BatchPoints = 131072;

void Write(const void* data, size_t length)
{
    // Nobody is listening any more: there is nothing left to do.
    if (length && fwrite(data, 1, length, output) != length) ExitProcess(2);
}
} // namespace

bool OpenOutput()
{
    output = _fdopen(_dup(_fileno(stdout)), "wb");
    if (!output || _setmode(_fileno(output), _O_BINARY) == -1 || _dup2(_fileno(stderr), _fileno(stdout))) return false;
    setvbuf(output, nullptr, _IOFBF, 1 << 20);
    return true;
}

void Send(uint32_t kind, std::initializer_list<Piece> pieces)
{
    const std::lock_guard<std::mutex> lock(writing);
    size_t length = 0;
    for (const Piece& piece : pieces) length += piece.length;
    const uint32_t head[2] = {kind, static_cast<uint32_t>(length)};
    Write(head, sizeof head);
    for (const Piece& piece : pieces) Write(piece.data, piece.length);
    if (kind != Triangles && kind != Lines && fflush(output)) ExitProcess(2);
}

void SendDone(uint32_t triangles, size_t placed, uint32_t unread, uint32_t leftOut, uint32_t unit)
{
    const uint32_t done[5] = {triangles, static_cast<uint32_t>(placed), unread, leftOut, unit};
    Send(Done, {{done, sizeof done}});
}

void Fail(uint32_t reason)
{
    Send(Failed, {{&reason, sizeof reason}});
    std::cerr.flush();
    // Straight out: taking a large model apart node by node takes seconds, and Windows needs none.
    ExitProcess(1);
}

void Report(double share)
{
    static std::mutex gate;
    const std::lock_guard<std::mutex> lock(gate);
    const auto percent = static_cast<uint32_t>(std::clamp(share, 0.0, 1.0) * 100 + 1e-6);
    if (percent <= last) return;
    last = percent;
    Send(Progress, {{&percent, sizeof percent}});
}

uint32_t Reported() { return last; }

void Trace(const std::string& stage)
{
    static const ULONGLONG start = GetTickCount64();
    std::cerr << stage + " at " + std::to_string(GetTickCount64() - start) + " ms\n";
}

size_t Cores() { return std::max(1u, std::thread::hardware_concurrency()); }

void ForEach(size_t count, size_t workers, const std::function<size_t(size_t)>& weight, double from, double to, const char* what,
             const std::function<void(size_t, size_t)>& work)
{
    std::vector<size_t> weights(count), order(count);
    for (size_t i = 0; i < count; i++) weights[i] = weight(i);
    std::iota(order.begin(), order.end(), size_t(0));
    std::stable_sort(order.begin(), order.end(), [&](size_t a, size_t b) { return weights[a] > weights[b]; });
    const size_t all = std::max<size_t>(std::accumulate(weights.begin(), weights.end(), size_t(0)), 1);

    std::atomic<size_t> next = 0, finished = 0;
    std::atomic<bool> outOfMemory = false;
    std::mutex gate;
    const auto worker = [&](size_t me)
    {
        for (size_t i; (i = next++) < count && !outOfMemory;)
        {
            try
            {
                work(order[i], me);
            }
            catch (const std::bad_alloc&)
            {
                outOfMemory = true;
            }
            catch (const std::exception& ex)
            {
                // The rest of the model is still worth showing.
                const std::lock_guard<std::mutex> lock(gate);
                std::cerr << "One of size " << weights[order[i]] << " could not be " << what << ": " << ex.what() << "\n";
            }
            Report(from + (to - from) * (finished += weights[order[i]]) / all);
        }
    };
    std::vector<std::thread> threads;
    for (size_t i = 1; i < std::min(workers, count); i++) threads.emplace_back(worker, i);
    worker(0);
    for (std::thread& thread : threads) thread.join();
    if (outOfMemory) throw std::bad_alloc();
}

Source::Source(const std::wstring& path, double to) : _file(_wfsopen(path.c_str(), L"rb", _SH_DENYNO)), _to(to), _buffer(1 << 20)
{
    if (!_file) return;
    _fseeki64(_file, 0, SEEK_END);
    _length = _ftelli64(_file);
    _fseeki64(_file, 0, SEEK_SET);
}

Source::~Source()
{
    if (_file) fclose(_file);
}

size_t Source::Read(char* to, long long at, size_t length)
{
    if (at != _at) _fseeki64(_file, at, SEEK_SET);
    const size_t got = fread(to, 1, length, _file);
    _at = at + static_cast<long long>(got);
    Report(_to * _at / _length);
    return got;
}

Source::int_type Source::underflow()
{
    const size_t got = Read(_buffer.data(), _at, _buffer.size());
    if (!got) return traits_type::eof();
    setg(_buffer.data(), _buffer.data(), _buffer.data() + got);
    return traits_type::to_int_type(*gptr());
}

int32_t Tree::Add(std::string name, int32_t parent, int32_t part)
{
    _nodes.push_back({std::move(name), parent, part});
    return static_cast<int32_t>(_nodes.size() - 1);
}

void Tree::Send(const std::function<bool(int32_t)>& drawn) const
{
    // Parents come before what is in them: from the end, whatever is wanted wants its parent.
    std::vector<int32_t> place(_nodes.size(), None);
    for (size_t i = _nodes.size(); i--;)
    {
        if (_nodes[i].part != None && drawn(_nodes[i].part)) place[i] = 0;
        if (place[i] != None && _nodes[i].parent != None) place[_nodes[i].parent] = 0;
    }
    std::string names, parents, parts;
    int32_t count = 0;
    for (size_t i = 0; i < _nodes.size(); i++)
    {
        if (place[i] == None) continue;
        place[i] = count++;
        const Node& node = _nodes[i];
        names += names.empty() ? "\"" : ",\"";
        for (const char c : node.name)
        {
            char code[8];
            if (c == '"' || c == '\\') (names += '\\') += c;
            else if (static_cast<unsigned char>(c) < 32) names.append(code, snprintf(code, sizeof code, "\\u%04x", c));
            else names += c;
        }
        names += '"';
        (parents += parents.empty() ? "" : ",") += std::to_string(node.parent == None ? None : place[node.parent]);
        (parts += parts.empty() ? "" : ",") += std::to_string(node.part != None && drawn(node.part) ? node.part : None);
    }
    const std::string json = "{\"names\":[" + names + "],\"parents\":[" + parents + "],\"parts\":[" + parts + "]}";
    ::Send(Structure, {{json.data(), json.size()}});
}

uint8_t Solidity(double alpha)
{
    if (!(alpha < 0.99)) return 255;
    return static_cast<uint8_t>(std::lround(std::max(alpha, 0.1) * 255));
}

void Batches::Begin(size_t points, bool seeThrough)
{
    _now = seeThrough ? &_clear : &_solid;
    if (_now->xyz.size() / 3 + points > BatchPoints) FlushTriangles(*_now);
    _now->first = static_cast<uint32_t>(_now->xyz.size() / 3);
}

void Batches::Add(const Point& point, const Point& normal, Color color)
{
    Put(_now->xyz, point);
    const double size = std::sqrt(normal.x * normal.x + normal.y * normal.y + normal.z * normal.z);
    const double scale = size > 0 ? 32767 / size : 0;
    for (const double n : {normal.x, normal.y, normal.z, 0.0}) _now->normals.push_back(static_cast<int16_t>(std::lround(n * scale)));
    for (const uint8_t c : {color.r, color.g, color.b, color.a}) _now->rgba.push_back(c);
}

void Batches::Line(const Point& from, const Point& to)
{
    if (_lines.size() / 3 + 2 > BatchPoints) FlushLines();
    Mark(_lineParts, _lines.size() / 3);
    Put(_lines, from);
    Put(_lines, to);
}

void Batches::Flush()
{
    FlushTriangles(_solid);
    FlushTriangles(_clear);
    FlushLines();
}

void Batches::Put(std::vector<float>& to, const Point& p)
{
    // Floats hold seven digits. A plant drawn at its map coordinates needs them near the origin.
    if (!_hasOrigin) _origin = p;
    _hasOrigin = true;
    for (const double v : {p.x - _origin.x, p.y - _origin.y, p.z - _origin.z}) to.push_back(static_cast<float>(v));
}

void Batches::FlushTriangles(Batch& batch)
{
    if (!batch.indices.empty())
    {
        const uint32_t counts[3] = {static_cast<uint32_t>(batch.xyz.size() / 3), static_cast<uint32_t>(batch.indices.size()), static_cast<uint32_t>(batch.parts.size() / 2)};
        Send(Triangles, {{counts, sizeof counts}, {batch.xyz.data(), batch.xyz.size() * 4}, {batch.indices.data(), batch.indices.size() * 4},
                         {batch.normals.data(), batch.normals.size() * 2}, {batch.rgba.data(), batch.rgba.size()}, {batch.parts.data(), batch.parts.size() * 4}});
    }
    _sent += batch.indices.size() / 3;
    batch.xyz.clear();
    batch.indices.clear();
    batch.normals.clear();
    batch.rgba.clear();
    batch.parts.clear();
}

void Batches::FlushLines()
{
    const uint32_t counts[2] = {static_cast<uint32_t>(_lines.size() / 3), static_cast<uint32_t>(_lineParts.size() / 2)};
    if (!_lines.empty()) Send(Lines, {{counts, sizeof counts}, {_lines.data(), _lines.size() * 4}, {_lineParts.data(), _lineParts.size() * 4}});
    _lines.clear();
    _lineParts.clear();
}
