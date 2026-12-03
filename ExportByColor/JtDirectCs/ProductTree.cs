using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

partial class Program
{
    private sealed class Product
    {
        internal int Parent;
        internal string Name;
    }

    private static List<Product> products;
    private static double? millimetersPerUnit;
    private static readonly Regex GeneratedMesh = new Regex(@"^Mesh_[0-9]+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex GeneratedRep = new Regex(@"^cgr[0-9]+(?:_[0-9]+)?_ReferenceRep$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static void ApplyProperty(int id, string key, int valueId)
    {
        if (key == "JT_LLPROP_SHAPEIMPL")
        {
            nodes[id].Segment = nodes[valueId].Segment;
            return;
        }
        if (products == null) return;
        switch (key)
        {
            case "JT_PROP_NAME": nodes[id].Name = nodes[valueId].Text; break;
            case "PLM_ExternalID::": nodes[id].ExternalId = nodes[valueId].Text; break;
            case "V_usage::": nodes[id].Usage = nodes[valueId].Text; break;
            case "JT_PROP_MEASUREMENT_UNITS": nodes[id].Units = nodes[valueId].Text; break;
        }
    }

    private static string ProductName(Node node)
    {
        if (!string.IsNullOrWhiteSpace(node.ExternalId)) return node.ExternalId.Trim();
        if (string.IsNullOrWhiteSpace(node.Name)) return null;
        string name = node.Name.Trim();
        int suffix = name.IndexOf(';');
        if (suffix >= 0) name = name.Substring(0, suffix);
        if (name.EndsWith(".asm", StringComparison.OrdinalIgnoreCase)) name = name.Substring(0, name.Length - 4);
        else if (name.EndsWith(".part", StringComparison.OrdinalIgnoreCase)) name = name.Substring(0, name.Length - 5);
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    private static bool IsRepresentation(Node node, string name)
    {
        return string.Equals(node.Usage, "3DShape", StringComparison.OrdinalIgnoreCase) ||
            (name != null && (GeneratedRep.IsMatch(name) ||
                              (string.IsNullOrWhiteSpace(node.ExternalId) && GeneratedMesh.IsMatch(name))));
    }

    private static int SelectProduct(Node node, int product, bool definition, ref bool representation)
    {
        if (!string.IsNullOrWhiteSpace(node.Units))
        {
            double scale = ToMillimeters(node.Units);
            if (millimetersPerUnit.HasValue && millimetersPerUnit.Value != scale)
                throw new NotSupportedException("JT assembly uses mixed measurement units");
            millimetersPerUnit = scale;
        }
        if (representation) return product;
        string name = ProductName(node);
        if (IsRepresentation(node, name))
        {
            representation = true;
            return product;
        }
        if (definition || node.Type == "10dd103e") return product;
        if (node.Type == "10dd102a")
        {
            var target = nodes[node.Children.Single()];
            string targetName = ProductName(target);
            if (IsRepresentation(target, targetName))
            {
                representation = true;
                return product;
            }
            name = name ?? targetName ?? "Instance " + node.Id;
        }
        else if (node.Type != "ce357245" && node.Type != "ce357244" && node.Type != "10dd101b")
            return product;
        if (name == null || (node.Type == "ce357244" && name == products[product].Name)) return product;
        return AddProduct(product, name);
    }

    private static int AddProduct(int parent, string name)
    {
        int index = products.Count;
        products.Add(new Product { Parent = parent, Name = name });
        return index;
    }

    private static double ToMillimeters(string units)
    {
        switch (units.Trim().ToLowerInvariant())
        {
            case "millimeter": case "millimeters": case "mm": return 1;
            case "centimeter": case "centimeters": case "cm": return 10;
            case "meter": case "meters": case "m": return 1000;
            case "micrometer": case "micrometers": return 0.001;
            case "inch": case "inches": case "in": return 25.4;
            case "foot": case "feet": case "ft": return 304.8;
            default: throw new NotSupportedException("Unsupported JT measurement units: " + units);
        }
    }

    private static void WriteProductTree(string path, byte[] hash)
    {
        using (var writer = new BinaryWriter(File.Open(path, FileMode.CreateNew)))
        {
            writer.Write("JT-PRODUCT-TREE-1");
            writer.Write(hash);
            writer.Write(millimetersPerUnit ?? 1);
            writer.Write(products.Count);
            foreach (var product in products)
            {
                writer.Write(product.Parent);
                writer.Write(product.Name);
            }
            writer.Write(bindings.Count);
            // Use the same stable order that assigns surface numbers in the mesh.
            foreach (var binding in bindings.OrderBy(binding => binding.Segment.Ordinal))
                writer.Write(binding.Product);
        }
    }
}
