using System;
using System.Collections.Generic;

namespace Seele.DccBridge.Editor
{
    [Serializable]
    public sealed class SeeleAssetManifest
    {
        public string asset_id;
        public int revision;
        public string format;
        public string unit;
        public string up_axis;
        public List<SeeleManifestFile> files = new List<SeeleManifestFile>();
        public List<SeeleMaterialManifest> materials = new List<SeeleMaterialManifest>();
    }

    [Serializable]
    public sealed class SeeleManifestFile
    {
        public string type;
        public string name;
        public string url;
        public string sha256;
    }

    [Serializable]
    public sealed class SeeleMaterialManifest
    {
        public string name;
        public string shader;
        public string base_color_texture;
        public string normal_texture;
        public string metallic_roughness_texture;
    }
}
