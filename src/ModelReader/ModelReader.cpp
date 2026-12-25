// Reads a model file and writes its surfaces to standard output as triangles: STEP, IGES and BREP
// with Open CASCADE, IFC with web-ifc. A process of its own, for three reasons: it is 64-bit native code, so a plant model of
// hundreds of megabytes has the memory it needs; everything it used is given back the moment it
// ends; and a file that brings a library down does not take EasyPDF with it.
//
//   EasyPDF.ModelReader.exe <file>
//
// Standard output is a run of messages, each an 8-byte head (kind, payload length: little-endian
// uint32) and its payload:
//   1 progress   uint32 per cent
//   2 triangles  uint32 points, uint32 corners, uint32 parts, then float xyz[3] for each point, uint32 point for
//                each corner, int16 normal[4] and uint8 rgba[4] for each point; Y up, near the origin.
//                All of a message can be seen through (every a is below 255) or none of it.
//                Last, uint32 part and uint32 first corner for each part in it
//   5 lines      uint32 points, uint32 parts, then float xyz[3] for each point, two and two a piece of
//                the parts' edges, and uint32 part and uint32 first point for each part in it
//   6 structure  UTF-8 JSON: { names: [], parents: [], parts: [] }, one of each for every assembly and
//                part, those before what is in them. parents: a place in the list or -1; parts: the
//                number the part's triangles have, or -1
//   3 done       uint32 triangles, uint32 parts placed, uint32 bodies and files that could not be read,
//                uint32 parts left out because the model is larger than can be drawn,
//                uint32 millimetres in one of the points' units
//   4 failed     uint32 reason: 1 not readable, 2 nothing to draw, 3 out of memory
// Standard input is only watched: it closes when EasyPDF closes the window, or is gone, and the
// reader then stops wherever it is. Standard error is for the log.

#include "Output.h"

#include <cwctype>
#include <iostream>
#include <new>
#include <thread>

int wmain(int count, wchar_t** arguments)
{
    if (count != 2) return 64;
    // A crash is EasyPDF's to report, not a dialog's.
    SetErrorMode(SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX);
    if (!OpenOutput()) return 65;
    std::thread([]
    {
        char byte;
        DWORD got;
        while (ReadFile(GetStdHandle(STD_INPUT_HANDLE), &byte, 1, &got, nullptr) && got) {}
        ExitProcess(3);
    }).detach();

    const std::wstring path = arguments[1];
    std::wstring extension = path.substr(std::min(path.size(), path.find_last_of(L'.') + 1));
    for (wchar_t& c : extension) c = std::towlower(c);
    Trace("Started");
    try
    {
        if (extension == L"ifc") ReadIfc(path);
        else ReadCad(path, extension);
    }
    catch (const std::bad_alloc&) { Fail(OutOfMemory); }
    catch (const std::exception& ex)
    {
        std::cerr << ex.what() << "\n";
        Fail(NotReadable);
    }
    std::cerr.flush();
    ExitProcess(0);
}
