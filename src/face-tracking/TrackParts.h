#pragma once

using Session = OrtPtr<OrtSession, &OrtApi::ReleaseSession>;

struct PartSessions
{
    Session brow, eye, lips, lipZip, nasolabialNose, chin, teeth, teethConfidence;
};

static PartSessions LoadPartSessions(const Path& directory, const OrtEnv* env, const OrtSessionOptions* options)
{
    auto load = [&](const wchar_t* name)
    {
        return Session(LoadSession(directory / name, env, options));
    };
    return {load(L"LeftBrowWholeFace.uasset"), load(L"LeftEye.uasset"), load(L"Lips.uasset"),
        load(L"LipZip.uasset"), load(L"NasolabialNose.uasset"), load(L"Chin.uasset"),
        load(L"Teeth.uasset"), load(L"TeethConfidence.uasset")};
}

static std::array<Point, 159> ExpandFace(const std::array<Point, 131>& sparse)
{
    struct Insertion { int target, a, b; };
    constexpr std::array<Insertion, 28> insertions{{
        {18,17,18}, {20,18,19}, {22,19,20}, {24,20,21}, {27,22,23}, {29,23,24}, {31,24,25}, {33,25,17},
        {35,26,27}, {37,27,28}, {39,28,29}, {41,29,30}, {44,31,32}, {46,32,33}, {48,33,34}, {50,34,26},
        {71,54,55}, {73,55,56}, {75,56,57}, {77,57,58}, {79,58,59}, {81,59,54},
        {83,60,61}, {85,61,62}, {87,62,63}, {89,63,64}, {91,64,65}, {93,65,60}
    }};
    std::array<Point, 159> face{};
    auto next = insertions.begin();
    size_t input = 0;
    for (int output = 0; output < int(face.size()); ++output)
    {
        if (next != insertions.end() && next->target == output)
        {
            face[output] = (sparse[next->a] + sparse[next->b]) * .5f;
            ++next;
        }
        else
        {
            face[output] = sparse[input++];
        }
    }
    return face;
}

static Crop RegionCrop(const Image& image, std::initializer_list<Point> points,
    float angle, int edge, bool flip = false)
{
    const float cosine = std::cos(angle), sine = std::sin(angle);
    Point low{float(image.width), float(image.height)}, high{0, 0};
    for (const Point point : points)
    {
        const Point rotated{cosine * point.x + sine * point.y, -sine * point.x + cosine * point.y};
        low.x = std::min(low.x, rotated.x);
        low.y = std::min(low.y, rotated.y);
        high.x = std::max(high.x, rotated.x);
        high.y = std::max(high.y, rotated.y);
    }
    const float side = std::max(high.x - low.x, high.y - low.y);
    if (!std::isfinite(side) || side <= 1)
        throw std::runtime_error("The landmark crop is degenerate.");
    const Point middle = (low + high) * .5f;
    const Point center{cosine * middle.x - sine * middle.y, sine * middle.x + cosine * middle.y};
    const Point column = Point{cosine, sine} * (side / edge);
    const Point row = Point{-sine, cosine} * (side / edge);
    const float half = edge / 2.f;
    return flip ? Crop{center + (column - row) * half, column * -1, row}
                : Crop{center - (column + row) * half, column, row};
}

static void WritePoint(std::ostream& report, Point point)
{
    report << '[' << point.x << ',' << point.y << ']';
}

static void WriteRegion(std::ostream& report, const char* name, const std::vector<float>& coordinates,
    std::initializer_list<Crop> crops)
{
    report << '"' << name << "\":[";
    const size_t count = coordinates.size() / crops.size();
    size_t start = 0;
    for (const Crop& crop : crops)
    {
        for (size_t index = 0; index < count; index += 2)
        {
            if (start + index)
                report << ',';
            WritePoint(report, crop.At(coordinates[start + index], coordinates[start + index + 1]));
        }
        start += count;
    }
    report << ']';
}

static void TrackParts(std::ostream& report, const Image& image, const PartSessions& models,
    const OrtMemoryInfo* memory, const std::array<Point, 131>& sparse)
{
    const auto p = ExpandFace(sparse);
    const float angle = std::atan2(float(int(p[82].y) - int(p[70].y)), float(int(p[82].x) - int(p[70].x)));
    const auto broadFace = {p[21] * 2 - p[141], p[38] * 2 - p[150], p[0] * 2 - p[70],
        p[16] * 2 - p[82], p[8] * 2 - p[112], p[62] * 3 - p[51] * 2};
    const auto mouth = {p[154], p[62], p[158], p[8], p[154] * 2 - p[94], p[158] * 2 - p[106],
        p[112] * 2 - (p[94] + p[106]) * .5f};

    const Crop browRight = RegionCrop(image, broadFace, angle, 256, true);
    const Crop browLeft = RegionCrop(image, broadFace, angle, 256);
    const auto brows = Run(models.brow.get(), memory, image, {browRight, browLeft}, 256, false,
        "hgnet_left_brow_whole_face_input:0", {{"landmarks_left_brow_whole_face:0", 2 * 48 * 2}});

    const Crop eyeRight = RegionCrop(image, {p[51], p[52], p[17], p[18], p[19], p[20], p[21],
        p[22], p[23], p[24], p[25]}, angle, 512, true);
    const Crop eyeLeft = RegionCrop(image, {p[51], p[52], p[34], p[35], p[36], p[37], p[38],
        p[39], p[40], p[41], p[42]}, angle, 512);
    const auto eyes = Run(models.eye.get(), memory, image, {eyeRight, eyeLeft}, 512, false,
        "hgnet_left_eye_iris_input:0", {{"landmarks_left_eye_iris:0", 2 * 64 * 2}});

    const Crop lip = RegionCrop(image, mouth, angle, 512);
    const auto lips = Run(models.lips.get(), memory, image, {lip}, 512, false,
        "hgnet_lip_input:0", {{"landmarks_lip:0", 216 * 2}});

    const Crop zip = RegionCrop(image, mouth, angle, 256);
    const auto lipZip = Run(models.lipZip.get(), memory, image, {zip}, 256, false,
        "hgnet_lipzip_input:0", {{"landmarks_lipzip:0", 2 * 2}});

    const Crop nose = RegionCrop(image, {p[4], p[8], p[12], p[53], p[57], p[67]}, angle, 256);
    const auto nasal = Run(models.nasolabialNose.get(), memory, image, {nose}, 256, false,
        "hgnet_nasolabial_nose_input:0", {{"landmarks_nasolabial_nose:0", 99 * 2}});

    const Crop jaw = RegionCrop(image, broadFace, angle, 512);
    const auto chin = Run(models.chin.get(), memory, image, {jaw}, 512, false,
        "hgnet_chin_input:0", {{"landmarks_chin:0", 49 * 2}});

    const Crop teeth = RegionCrop(image, {p[154], p[62], p[158], p[8]}, angle, 256);
    const auto tooth = Run(models.teeth.get(), memory, image, {teeth}, 256, false,
        "hgnet_teeth_input:0", {{"landmarks_teeth:0", 4 * 2}});

    const Crop toothConfidence = RegionCrop(image, {p[98], p[100], p[102], p[110], p[112], p[114]}, angle, 256);
    const auto confidence = Run(models.teethConfidence.get(), memory, image, {toothConfidence}, 256, false,
        "hgnet_teeth_smaller_patch_input:0", {{"confidence_teeth_smaller_patch:0", 4}});

    report << ",\"regionAngle\":" << angle << ",\"regions\":{";
    WriteRegion(report, "brows", brows[0], {browRight, browLeft});
    report << ',';
    WriteRegion(report, "eyes", eyes[0], {eyeRight, eyeLeft});
    report << ',';
    WriteRegion(report, "lips", lips[0], {lip});
    report << ',';
    WriteRegion(report, "lipContact", lipZip[0], {zip});
    report << ',';
    WriteRegion(report, "nasolabialNose", nasal[0], {nose});
    report << ',';
    WriteRegion(report, "chin", chin[0], {jaw});
    report << ',';
    WriteRegion(report, "teeth", tooth[0], {teeth});
    report << "},\"teethConfidence\":[" << confidence[0][0] << ',' << confidence[0][1] << ','
        << confidence[0][2] << ',' << confidence[0][3] << ']';
}
