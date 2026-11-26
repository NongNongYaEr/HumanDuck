#define NOMINMAX
#include <windows.h>
#include <wincodec.h>
#include <wrl/client.h>
#include <onnxruntime_c_api.h>
#include <algorithm>
#include <array>
#include <cmath>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <iomanip>
#include <iostream>
#include <memory>
#include <stdexcept>
#include <string>
#include <vector>

using Microsoft::WRL::ComPtr;
using Path = std::filesystem::path;
static const OrtApi* api;

static void Check(OrtStatus* status)
{
    if (!status)
        return;
    std::string message = api->GetErrorMessage(status);
    api->ReleaseStatus(status);
    throw std::runtime_error(message);
}

static void Check(HRESULT result)
{
    if (FAILED(result))
        throw std::runtime_error("WIC failed, HRESULT " + std::to_string(result));
}

template<class T, auto Release>
struct Releaser
{
    void operator()(T* value) const noexcept { (api->*Release)(value); }
};

template<class T, auto Release>
using OrtPtr = std::unique_ptr<T, Releaser<T, Release>>;

struct Image
{
    UINT width = 0;
    UINT height = 0;
    std::vector<uint8_t> bgra;
};

static Image ReadImage(IWICImagingFactory* factory, const Path& path)
{
    ComPtr<IWICBitmapDecoder> decoder;
    Check(factory->CreateDecoderFromFilename(path.c_str(), nullptr, GENERIC_READ,
        WICDecodeMetadataCacheOnDemand, &decoder));
    ComPtr<IWICBitmapFrameDecode> frame;
    Check(decoder->GetFrame(0, &frame));
    ComPtr<IWICFormatConverter> converter;
    Check(factory->CreateFormatConverter(&converter));
    Check(converter->Initialize(frame.Get(), GUID_WICPixelFormat32bppBGRA,
        WICBitmapDitherTypeNone, nullptr, 0, WICBitmapPaletteTypeCustom));
    Image image;
    Check(converter->GetSize(&image.width, &image.height));
    if (!image.width || !image.height || image.width > 4096 || image.height > 4096)
        throw std::runtime_error("Invalid input image dimensions.");
    image.bgra.resize(image.width * image.height * 4);
    Check(converter->CopyPixels(nullptr, image.width * 4,
        static_cast<UINT>(image.bgra.size()), image.bgra.data()));
    return image;
}

static OrtSession* LoadSession(const Path& path, const OrtEnv* env, const OrtSessionOptions* options)
{
    std::ifstream stream(path, std::ios::binary | std::ios::ate);
    const auto size = stream.tellg();
    if (size < 1024 || size > 100'000'000)
        throw std::runtime_error("Unexpected installed model size.");
    std::vector<uint8_t> bytes(static_cast<size_t>(size));
    stream.seekg(0);
    if (!stream.read(reinterpret_cast<char*>(bytes.data()), size))
        throw std::runtime_error("Could not read installed model.");
    const std::array<uint8_t, 9> record = {5, 0, 0, 0, 'o', 'n', 'n', 'x', 0};
    const auto limit = bytes.begin() + std::min<size_t>(bytes.size(), 8192);
    const auto marker = std::search(bytes.begin(), limit, record.begin(), record.end());
    if (marker == limit || std::search(marker + record.size(), limit, record.begin(), record.end()) != limit)
        throw std::runtime_error("Missing unique installed model record.");
    const size_t start = static_cast<size_t>(marker - bytes.begin()) + record.size() + sizeof(uint64_t);
    uint64_t length = 0;
    std::memcpy(&length, bytes.data() + start - sizeof(length), sizeof(length));
    if (length < 1024 || length > bytes.size() - start || bytes[start] != 8)
        throw std::runtime_error("Invalid installed model data bounds.");
    OrtSession* session = nullptr;
    Check(api->CreateSessionFromArray(env, bytes.data() + start, static_cast<size_t>(length), options, &session));
    return session;
}

struct Point
{
    float x, y;
    Point operator+(Point other) const { return {x + other.x, y + other.y}; }
    Point operator-(Point other) const { return {x - other.x, y - other.y}; }
    Point operator*(float factor) const { return {x * factor, y * factor}; }
};

struct Crop
{
    Point origin, column, row;
    Point At(float x, float y) const { return origin + column * x + row * y; }
};

static float Sample(const Image& image, float x, float y, int channel)
{
    if (x < 0 || y < 0 || x > image.width - 1 || y > image.height - 1)
        return 0;
    const auto x0 = static_cast<UINT>(x);
    const auto y0 = static_cast<UINT>(y);
    const auto x1 = static_cast<UINT>(std::ceil(x));
    const auto y1 = static_cast<UINT>(std::ceil(y));
    const auto pixel = [&](UINT ix, UINT iy) { return image.bgra[(iy * image.width + ix) * 4 + channel]; };
    const float left = x1 - x, top = y1 - y;
    const float right = 1 - left, bottom = 1 - top;
    return std::floor(left * top * pixel(x0, y0) + right * top * pixel(x1, y0) +
        left * bottom * pixel(x0, y1) + right * bottom * pixel(x1, y1));
}

struct Output { const char* name; size_t count; };

static std::vector<std::vector<float>> Run(OrtSession* session, const OrtMemoryInfo* memory,
    const Image& image, std::initializer_list<Crop> crops, int edge, bool detector, const char* inputName,
    std::initializer_list<Output> outputSpecs)
{
    const int plane = edge * edge;
    std::vector<float> pixels(crops.size() * 3 * plane);
    auto* batch = pixels.data();
    for (const Crop& crop : crops)
    {
        for (int y = 0; y < edge; ++y)
            for (int x = 0; x < edge; ++x)
            {
                const Point source = crop.At(float(x), float(y));
                for (int channel = 0; channel < 3; ++channel)
                {
                    const float value = Sample(image, source.x, source.y, 2 - channel);
                    batch[channel * plane + y * edge + x] =
                        detector ? (value - 127) / 128 : (value / 255 - .5f) * std::sqrt(2.f);
                }
            }
        batch += 3 * plane;
    }
    const std::array<int64_t, 4> shape = {static_cast<int64_t>(crops.size()), 3, edge, edge};
    OrtValue* input = nullptr;
    Check(api->CreateTensorWithDataAsOrtValue(memory, pixels.data(), pixels.size() * sizeof(float),
        shape.data(), shape.size(), ONNX_TENSOR_ELEMENT_DATA_TYPE_FLOAT, &input));
    OrtPtr<OrtValue, &OrtApi::ReleaseValue> inputOwner(input);
    const OrtValue* inputs[] = {input};
    std::array<const char*, 2> outputNames{};
    std::transform(outputSpecs.begin(), outputSpecs.end(), outputNames.begin(),
        [](const Output& spec) { return spec.name; });
    OrtValue* outputs[2]{};
    OrtStatus* status = api->Run(session, nullptr, &inputName, inputs, 1,
        outputNames.data(), outputSpecs.size(), outputs);
    OrtPtr<OrtValue, &OrtApi::ReleaseValue> first(outputs[0]), second(outputs[1]);
    Check(status);
    std::vector<std::vector<float>> result(outputSpecs.size());
    for (size_t index = 0; index < outputSpecs.size(); ++index)
    {
        OrtTensorTypeAndShapeInfo* info = nullptr;
        Check(api->GetTensorTypeAndShape(outputs[index], &info));
        OrtPtr<OrtTensorTypeAndShapeInfo, &OrtApi::ReleaseTensorTypeAndShapeInfo> infoOwner(info);
        size_t count = 0;
        ONNXTensorElementDataType type{};
        Check(api->GetTensorShapeElementCount(info, &count));
        Check(api->GetTensorElementType(info, &type));
        if (count != outputSpecs.begin()[index].count || type != ONNX_TENSOR_ELEMENT_DATA_TYPE_FLOAT)
            throw std::runtime_error("Unexpected installed model tensor.");
        void* data = nullptr;
        Check(api->GetTensorMutableData(outputs[index], &data));
        const auto values = static_cast<const float*>(data);
        result[index].assign(values, values + count);
        if (!std::all_of(values, values + count, [](float value) { return std::isfinite(value); }))
            throw std::runtime_error("Non-finite model output.");
    }
    return result;
}

#include "TrackParts.h"

static void Track(std::ostream& report, const Image& image, OrtSession* detector, OrtSession* tracker,
    const PartSessions& parts, const OrtMemoryInfo* memory)
{
    const Crop full{{0, 0}, {image.width / 300.f, 0}, {0, image.height / 300.f}};
    const auto detection = Run(detector, memory, image, {full}, 300, true, "input",
        {{"output", 4212 * 2}, {"865", 4212 * 4}});
    size_t best = 0;
    for (size_t index = 1; index < 4212; ++index)
        if (detection[0][index * 2 + 1] > detection[0][best * 2 + 1])
            best = index;
    const float score = detection[0][best * 2 + 1];
    const auto box = detection[1].data() + best * 4;
    report << ",\"detectorScore\":" << score << ",\"box\":[" << box[0] << ',' << box[1]
        << ',' << box[2] << ',' << box[3] << ']';
    if (score <= .3f || box[2] <= box[0] || box[3] <= box[1])
    {
        report << ",\"accepted\":false,\"points\":[]";
        return;
    }
    const float edge = std::hypot((box[2] - box[0]) * image.width, (box[3] - box[1]) * image.height) * 256 / 192;
    const Crop crop{{((box[0] + box[2]) * image.width - edge) / 2,
        ((box[1] + box[3]) * image.height - edge) / 2}, {edge / 256, 0}, {0, edge / 256}};
    const auto tracking = Run(tracker, memory, image, {crop}, 256, false,
        "hgnet_input:0", {{"landmarks:0", 131 * 2}, {"score:0", 1}});
    const bool accepted = tracking[1][0] >= .5f;
    report << ",\"trackerScore\":" << tracking[1][0] << ",\"crop\":[" << crop.origin.x << ',' << crop.origin.y
        << ',' << edge << "],\"accepted\":" << (accepted ? "true" : "false") << ",\"points\":[";
    std::array<Point, 131> sparse{};
    if (accepted)
        for (size_t index = 0; index < 131; ++index)
        {
            if (index)
                report << ',';
            sparse[index] = crop.At(tracking[0][index * 2], tracking[0][index * 2 + 1]);
            WritePoint(report, sparse[index]);
        }
    report << ']';
    if (accepted)
        TrackParts(report, image, parts, memory, sparse);
}

int wmain(int argc, wchar_t** argv)
{
    try
    {
        if (argc < 6)
            throw std::runtime_error("Usage: TrackImage <ORT DLL> <detector> <tracker> <report.json> <PNG>...");
        const auto runtime = LoadLibraryExW(argv[1], nullptr,
            LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_DEFAULT_DIRS);
        if (!runtime)
            throw std::runtime_error("Could not load installed ONNX Runtime.");
        const auto get = reinterpret_cast<decltype(&OrtGetApiBase)>(GetProcAddress(runtime, "OrtGetApiBase"));
        if (!get || !(api = get()->GetApi(ORT_API_VERSION)))
            throw std::runtime_error("Installed ONNX Runtime API version mismatch.");
        OrtEnv* env = nullptr;
        Check(api->CreateEnv(ORT_LOGGING_LEVEL_ERROR, "HumanDuckLocalContourReal", &env));
        OrtPtr<OrtEnv, &OrtApi::ReleaseEnv> envOwner(env);
        Check(api->DisableTelemetryEvents(env));
        OrtSessionOptions* options = nullptr;
        Check(api->CreateSessionOptions(&options));
        OrtPtr<OrtSessionOptions, &OrtApi::ReleaseSessionOptions> optionsOwner(options);
        Check(api->SetIntraOpNumThreads(options, 1));
        Check(api->SetInterOpNumThreads(options, 1));
        OrtPtr<OrtSession, &OrtApi::ReleaseSession> detector(LoadSession(argv[2], env, options));
        OrtPtr<OrtSession, &OrtApi::ReleaseSession> tracker(LoadSession(argv[3], env, options));
        const PartSessions parts = LoadPartSessions(Path(argv[3]).parent_path(), env, options);
        OrtMemoryInfo* memory = nullptr;
        Check(api->CreateCpuMemoryInfo(OrtArenaAllocator, OrtMemTypeDefault, &memory));
        OrtPtr<OrtMemoryInfo, &OrtApi::ReleaseMemoryInfo> memoryOwner(memory);
        Check(CoInitializeEx(nullptr, COINIT_MULTITHREADED));
        ComPtr<IWICImagingFactory> factory;
        Check(CoCreateInstance(CLSID_WICImagingFactory, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&factory)));
        std::ofstream report(Path(argv[4]), std::ios::trunc);
        report.exceptions(std::ios::badbit | std::ios::failbit);
        report << std::setprecision(9) << "{\n\"runtime\":\"" << get()->GetVersionString() << "\",\"views\":[\n";
        for (int index = 5; index < argc; ++index)
        {
            if (index > 5)
                report << ",\n";
            const Path imagePath = argv[index];
            report << "{\"name\":\"" << imagePath.stem().string() << '"';
            Track(report, ReadImage(factory.Get(), imagePath), detector.get(), tracker.get(), parts, memory);
            report << '}';
        }
        report << "\n]}\n";
        factory.Reset();
        CoUninitialize();
        return 0;
    }
    catch (const std::exception& error)
    {
        std::cerr << error.what() << '\n';
        return 1;
    }
}
