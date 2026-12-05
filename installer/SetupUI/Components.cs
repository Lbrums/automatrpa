namespace AutomatRpa.Setup
{
    using System.Collections.Generic;
    using System.IO;
    using System.Runtime.Serialization;
    using System.Runtime.Serialization.Json;

    /// <summary>A component of the setup, from components.json (ADR-014): the setup lists what it installs and what a
    /// later version adds (the visual studio of V2), so a new component is a new package in the chain, a new entry
    /// here and its texts, without a new wizard.</summary>
    [DataContract]
    public sealed class ComponentInfo
    {
        /// <summary>Its id, as the bundle's package and the Mode variable know it.</summary>
        [DataMember(Name = "id")]
        public string Id { get; set; } = string.Empty;

        /// <summary>Its name in English.</summary>
        [DataMember(Name = "name")]
        public string Name { get; set; } = string.Empty;

        /// <summary>Its name in Portuguese.</summary>
        [DataMember(Name = "name_pt")]
        public string NamePt { get; set; } = string.Empty;

        /// <summary>What it is, in English.</summary>
        [DataMember(Name = "description")]
        public string Description { get; set; } = string.Empty;

        /// <summary>What it is, in Portuguese.</summary>
        [DataMember(Name = "description_pt")]
        public string DescriptionPt { get; set; } = string.Empty;

        /// <summary>Whether this setup installs it.</summary>
        [DataMember(Name = "available")]
        public bool Available { get; set; }

        /// <summary>The name in the language of the setup.</summary>
        public string DisplayName => Texts.Current.IsPortuguese && this.NamePt.Length > 0 ? this.NamePt : this.Name;

        /// <summary>The description in the language of the setup.</summary>
        public string DisplayDescription => Texts.Current.IsPortuguese && this.DescriptionPt.Length > 0 ? this.DescriptionPt : this.Description;

        /// <summary>The components that are not available yet; none when the file is missing or unreadable.</summary>
        public static IReadOnlyList<ComponentInfo> Load(string path)
        {
            var result = new List<ComponentInfo>();
            try
            {
                using (var stream = File.OpenRead(path))
                {
                    if (new DataContractJsonSerializer(typeof(ComponentInfo[])).ReadObject(stream) is ComponentInfo[] all)
                    {
                        foreach (var component in all)
                        {
                            if (!component.Available)
                            {
                                result.Add(component);
                            }
                        }
                    }
                }
            }
            catch (IOException)
            {
            }
            catch (SerializationException)
            {
            }

            return result;
        }
    }
}
