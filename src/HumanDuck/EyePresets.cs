namespace HumanDuck;

internal static class EyePresets
{
    // Read from the installed UE 5.8.4 EyePresets data asset. All twelve pairs have matching sides.
    // EyePresets asset SHA-256 491AA7602DA77B5869808E19487E61AA47331D93D59CD35B0D8E22775B274966
    // Preview RGB samples the installed T_iris_color_picker in linear color. UE uses the stored UV.
    // Picker asset SHA-256 ED83C7037CA347DB118D42D7CC0A1D23F4C0988EA2AA7D3AF0166B1608D1A8E4
    private static readonly EyeAppearance Common = new()
    {
        Dilation = .955000043f, TransmissionSpread = .115000002f, VascularityCoverage = .200000003f
    };

    internal static IReadOnlyList<EyeAppearance> Stock { get; } = Array.AsReadOnly<EyeAppearance>([
        Common with // Preset 001
        {
            Pattern = 6, Structural = true,
            Primary = new(.0612460542f, .0343398068f, .0176419545f), Secondary = new(.0409151969f, .0251868596f, .0144438436f),
            PrimaryPaletteUv = new(.87511915f, .264062405f),
            SecondaryPaletteUv = new(.962574661f, .141666457f),
            Blend = .535857439f, BlendSoftness = .5f, Shadow = .75f,
            RingSize = .775000036f, RingSoftness = .0850000083f, RingColor = new(.811457932f),
            Saturation = .579999983f, Tint = new(1f), Feather = .720000029f,
            CorneaSize = .163399994f, LimbusSoftness = .0600000024f, LimbusColor = new(.846873462f, .896269679f, 1f),
            CustomScleraTint = true, ScleraTint = new(.832291305f, .740392745f, .694443405f),
            TransmissionColor = new(.803124726f), Vascularity = .5f
        },
        Common with // Preset 002
        {
            Pattern = 0, Structural = true,
            Primary = new(.138431615f, .0822827071f, .0423114106f), Secondary = new(.05612849f, .0343398068f, .019382361f),
            PrimaryPaletteUv = new(.854066968f, .651561737f),
            SecondaryPaletteUv = new(.951674163f, .251562119f),
            Blend = .535857439f, BlendSoftness = .5f, Shadow = .75f,
            RingSize = .775000036f, RingSoftness = .0850000083f, RingColor = new(.811457932f),
            Saturation = .699999988f, Tint = new(1f), Feather = .720000029f,
            CorneaSize = .163399994f, LimbusSoftness = .0719999969f, LimbusColor = new(.846873462f, .896269679f, 1f),
            CustomScleraTint = true, ScleraTint = new(.878124893f, .805557907f, .769274354f),
            TransmissionColor = new(.803124726f), Vascularity = .5f
        },
        Common with // Preset 003
        {
            Pattern = 5, Structural = false,
            Primary = new(.162029376f, .109461711f, .0684781698f), Secondary = new(.086500462f, .052860647f, .0284260395f),
            PrimaryPaletteUv = new(.86172235f, .807812691f),
            SecondaryPaletteUv = new(.930621982f, .426562309f),
            Blend = .837016463f, BlendSoftness = .5f, Shadow = .999774575f,
            RingSize = .775000036f, RingSoftness = .0858487785f, RingColor = new(.628124893f),
            Saturation = .856894433f, Tint = new(1f), Feather = .660000026f,
            CorneaSize = .163399994f, LimbusSoftness = .0719999969f, LimbusColor = new(.846873462f, .896269679f, 1f),
            CustomScleraTint = true, ScleraTint = new(.878124893f, .837268054f, .816839576f),
            TransmissionColor = new(.803124726f), Vascularity = .5f
        },
        Common with // Preset 004
        {
            Pattern = 6, Structural = true,
            Primary = new(.0953074666f, .116970668f, .13563333f), Secondary = new(.052860647f, .0722718507f, .086500462f),
            PrimaryPaletteUv = new(.235884815f, .770312309f),
            SecondaryPaletteUv = new(.283731699f, .495312691f),
            Blend = .626733243f, BlendSoftness = .769999981f, Shadow = .536353588f,
            RingSize = .806219101f, RingSoftness = .0850000083f, RingColor = new(.840624511f),
            Saturation = .379999995f, Tint = new(1f), Feather = .720000029f,
            CorneaSize = .163800001f, LimbusSoftness = .0719999969f, LimbusColor = new(.846873462f, .896269679f, 1f),
            CustomScleraTint = false, ScleraTint = new(.945812583f, .931676745f, .924608827f),
            TransmissionColor = new(.853800714f, .864414752f, .882291138f), Vascularity = .200000003f
        },
        Common with // Preset 005
        {
            Pattern = 2, Structural = true,
            Primary = new(.144128471f, .162029376f, .174647404f), Secondary = new(.052860647f, .0722718507f, .086500462f),
            PrimaryPaletteUv = new(.233971402f, .989062309f),
            SecondaryPaletteUv = new(.283731699f, .495312691f),
            Blend = .7326805f, BlendSoftness = .769999981f, Shadow = .890019715f,
            RingSize = .806219101f, RingSoftness = .0850000083f, RingColor = new(.636458099f),
            Saturation = .379999995f, Tint = new(1f), Feather = .720000029f,
            CorneaSize = .163800001f, LimbusSoftness = .0719999969f, LimbusColor = new(.846873462f, .896269679f, 1f),
            CustomScleraTint = false, ScleraTint = new(.945812583f, .931676745f, .924608827f),
            TransmissionColor = new(.853800714f, .864414752f, .882291138f), Vascularity = .200000003f
        },
        Common with // Preset 006
        {
            Pattern = 1, Structural = true,
            Primary = new(.144128471f, .162029376f, .174647404f), Secondary = new(.052860647f, .0722718507f, .086500462f),
            PrimaryPaletteUv = new(.233971402f, .989062309f),
            SecondaryPaletteUv = new(.283731699f, .495312691f),
            Blend = .7326805f, BlendSoftness = .769999981f, Shadow = .890019715f,
            RingSize = .775000036f, RingSoftness = .0850000083f, RingColor = new(.686457932f),
            Saturation = .439999998f, Tint = new(1f), Feather = .720000029f,
            CorneaSize = .163800001f, LimbusSoftness = .0719999969f, LimbusColor = new(.846873462f, .896269679f, 1f),
            CustomScleraTint = false, ScleraTint = new(.945812583f, .931676745f, .924608827f),
            TransmissionColor = new(.853800714f, .864414752f, .882291138f), Vascularity = .200000003f
        },
        Common with // Preset 007
        {
            Pattern = 7, Structural = true,
            Primary = new(.0886555863f, .086500462f, .0595112382f), Secondary = new(.05612849f, .0703600957f, .0648032667f),
            PrimaryPaletteUv = new(.454067111f, .6015625f),
            SecondaryPaletteUv = new(.364114702f, .4765625f),
            Blend = .626733243f, BlendSoftness = .769999981f, Shadow = .93106854f,
            RingSize = .806219101f, RingSoftness = .0850000083f, RingColor = new(.699999988f),
            Saturation = .5f, Tint = new(1f), Feather = .720000029f,
            CorneaSize = .163800001f, LimbusSoftness = .0719999969f, LimbusColor = new(.846873462f, .896269679f, 1f),
            CustomScleraTint = false, ScleraTint = new(.945812583f, .931676745f, .924608827f),
            TransmissionColor = new(.853800714f, .864414752f, .882291138f), Vascularity = .5f
        },
        Common with // Preset 008
        {
            Pattern = 4, Structural = false,
            Primary = new(.13563333f, .12743768f, .086500462f), Secondary = new(.0544802764f, .0703600957f, .0684781698f),
            PrimaryPaletteUv = new(.469377875f, .832812309f),
            SecondaryPaletteUv = new(.348803371f, .4765625f),
            Blend = .798335373f, BlendSoftness = .769999981f, Shadow = .865668654f,
            RingSize = .776958287f, RingSoftness = .0720000044f, RingColor = new(.623957932f),
            Saturation = .639999986f, Tint = new(1f), Feather = .640000045f,
            CorneaSize = .16281338f, LimbusSoftness = .0830155686f, LimbusColor = new(.796875f, .862399936f, 1f),
            CustomScleraTint = false, ScleraTint = new(.945812583f, .931676745f, .924608827f),
            TransmissionColor = new(.853800714f, .864414752f, .882291138f), Vascularity = .5f
        },
        Common with // Preset 009
        {
            Pattern = 6, Structural = true,
            Primary = new(.184474995f, .165132195f, .102241733f), Secondary = new(.0578054302f, .0684781698f, .0578054302f),
            PrimaryPaletteUv = new(.517225325f, 1f),
            SecondaryPaletteUv = new(.388994873f, .470312119f),
            Blend = .304270089f, BlendSoftness = .769999981f, Shadow = 1f,
            RingSize = .776958287f, RingSoftness = .0720000044f, RingColor = new(.623957932f),
            Saturation = .5f, Tint = new(1f), Feather = .640000045f,
            CorneaSize = .16281338f, LimbusSoftness = .0830155686f, LimbusColor = new(.796875f, .862399936f, 1f),
            CustomScleraTint = false, ScleraTint = new(.945812583f, .931676745f, .924608827f),
            TransmissionColor = new(.853800714f, .864414752f, .882291138f), Vascularity = .5f
        },
        Common with // Preset 010
        {
            Pattern = 6, Structural = false,
            Primary = new(.181164244f, .114435374f, .0595112382f), Secondary = new(.0761853815f, .0975873471f, .111932428f),
            PrimaryPaletteUv = new(.716268301f, .832812309f),
            SecondaryPaletteUv = new(.268420935f, .6640625f),
            Blend = .784069002f, BlendSoftness = .769999981f, Shadow = .794681847f,
            RingSize = .806219101f, RingSoftness = .0850000083f, RingColor = new(.853124619f, .727397978f, .626513362f),
            Saturation = .699999988f, Tint = new(1f), Feather = .720000029f,
            CorneaSize = .163800001f, LimbusSoftness = .0719999969f, LimbusColor = new(.846873462f, .896269679f, 1f),
            CustomScleraTint = false, ScleraTint = new(.945812583f, .931676745f, .924608827f),
            TransmissionColor = new(.853800714f, .864414752f, .882291138f), Vascularity = .200000003f
        },
        Common with // Preset 011
        {
            Pattern = 2, Structural = false,
            Primary = new(.181164244f, .114435374f, .0595112382f), Secondary = new(.0843762115f, .0953074666f, .0822827071f),
            PrimaryPaletteUv = new(.716268301f, .832812309f),
            SecondaryPaletteUv = new(.387080878f, .651562691f),
            Blend = .91728878f, BlendSoftness = .769999981f, Shadow = .978391945f,
            RingSize = .806219101f, RingSoftness = .0850000083f, RingColor = new(.853124619f, .727397978f, .626513362f),
            Saturation = .800000012f, Tint = new(1.10000002f), Feather = .720000029f,
            CorneaSize = .163800001f, LimbusSoftness = .0719999969f, LimbusColor = new(.846873462f, .896269679f, 1f),
            CustomScleraTint = false, ScleraTint = new(.945812583f, .931676745f, .924608827f),
            TransmissionColor = new(.853800714f, .864414752f, .882291138f), Vascularity = .200000003f
        },
        Common with // Preset 012
        {
            Pattern = 1, Structural = true,
            Primary = new(.144128471f, .162029376f, .174647404f), Secondary = new(.052860647f, .0722718507f, .086500462f),
            PrimaryPaletteUv = new(.233971402f, .989062309f),
            SecondaryPaletteUv = new(.283731699f, .495312691f),
            Blend = .7326805f, BlendSoftness = .769999981f, Shadow = .934202909f,
            RingSize = .775000036f, RingSoftness = .0850000083f, RingColor = new(.436457962f),
            Saturation = .200000003f, Tint = new(1.04999995f), Feather = .720000029f,
            CorneaSize = .163800001f, LimbusSoftness = .0719999969f, LimbusColor = new(.846873462f, .896269679f, 1f),
            CustomScleraTint = false, ScleraTint = new(.945812583f, .931676745f, .924608827f),
            TransmissionColor = new(.853800714f, .864414752f, .882291138f), Vascularity = .200000003f
        },
    ]);
}
