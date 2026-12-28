#include <BRep_Builder.hxx>
#include <BRepLib_ToolTriangulatedShape.hxx>
#include <BRepMesh_IncrementalMesh.hxx>
#include <BRep_Tool.hxx>
#include <Poly_Triangulation.hxx>
#include <Quantity_Color.hxx>
#include <STEPCAFControl_Reader.hxx>
#include <STEPConstruct_ExternRefs.hxx>
#include <STEPConstruct_Styles.hxx>
#include <StepVisual_StyledItem.hxx>
#include <StepVisual_Colour.hxx>
#include <StepRepr_RepresentationItem.hxx>
#include <Standard_Failure.hxx>
#include <StepBasic_Document.hxx>
#include <StepBasic_ProductDefinitionWithAssociatedDocuments.hxx>
#include <TCollection_HAsciiString.hxx>
#include <TDF_Tool.hxx>
#include <TDataStd_Name.hxx>
#include <NCollection_DataMap.hxx>
#include <TopTools_ShapeMapHasher.hxx>
#include <TDocStd_Document.hxx>
#include <TopExp_Explorer.hxx>
#include <TopoDS.hxx>
#include <TopoDS_Compound.hxx>
#include <TopoDS_Face.hxx>
#include <TopoDS_Iterator.hxx>
#include <TopTools_MapOfShape.hxx>
#include <TransferBRep.hxx>
#include <UnitsMethods_LengthUnit.hxx>
#include <XCAFDoc_ColorTool.hxx>
#include <XCAFDoc_DocumentTool.hxx>
#include <XCAFDoc_GraphNode.hxx>
#include <XCAFDoc_LayerTool.hxx>
#include <XCAFDoc_ShapeTool.hxx>
#include <XSControl_TransferReader.hxx>
#include <XSControl_WorkSession.hxx>

#include <algorithm>
#include <array>
#include <cmath>
#include <cstdint>
#include <filesystem>
#include <fstream>
#include <iomanip>
#include <iostream>
#include <limits>
#include <map>
#include <sstream>
#include <stdexcept>
#include <string>
#include <vector>

namespace
{
namespace fs = std::filesystem;
using Definitions = std::map<std::string, TDF_Label>;

std::string DefinitionId(const TDF_Label& label)
{
    TCollection_AsciiString entry;
    TDF_Tool::Entry(label, entry);
    std::string id(entry.ToCString());
    std::replace(id.begin(), id.end(), ':', '_');
    return id;
}

std::string Name(const TDF_Label& label)
{
    Handle(TDataStd_Name) attribute;
    if (!label.FindAttribute(TDataStd_Name::GetID(), attribute))
        return {};
    const auto& name = attribute->Get();
    std::vector<char> buffer(name.LengthOfCString() + 1);
    char* destination = buffer.data();
    name.ToUTF8CString(destination);
    return buffer.data();
}

std::string Xml(const std::string& value)
{
    std::string escaped;
    for (char c : value)
    {
        switch (c)
        {
        case '&': escaped += "&amp;"; break;
        case '<': escaped += "&lt;"; break;
        case '>': escaped += "&gt;"; break;
        case '"': escaped += "&quot;"; break;
        default:
            if (static_cast<unsigned char>(c) >= 32) escaped += c;
        }
    }
    return escaped;
}

bool HasOnlyCatiaSourceDocuments(const Handle(StepBasic_ProductDefinitionWithAssociatedDocuments)& product)
{
    bool found = false;
    for (int index = 1; index <= product->NbDocIds(); ++index)
    {
        const auto document = product->DocIdsValue(index);
        if (document.IsNull() || document->Name().IsNull() || document->Name()->IsEmpty()) continue;
        if (document->HasDescription() == Standard_False || document->Description().IsNull()) return false;
        TCollection_AsciiString name = document->Name()->String();
        TCollection_AsciiString description = document->Description()->String();
        name.LowerCase();
        description.LowerCase();
        if (!(description == "catpart document" && name.EndsWith(".catpart")) &&
            !(description == "catproduct document" && name.EndsWith(".catproduct"))) return false;
        found = true;
    }
    return found;
}

using FaceAlphaMap = NCollection_DataMap<TopoDS_Shape, Standard_Integer, TopTools_ShapeMapHasher>;

// STEP stores face transparency on presentation styles. OCCT exposes it only
// through STEPConstruct_Styles, so map each styled shape to its alpha byte.
void LoadFaceAlphas(const Handle(XSControl_WorkSession)& session, FaceAlphaMap& alphas)
{
    STEPConstruct_Styles styles(session);
    if (!styles.LoadStyles()) return;
    const auto reader = session->TransferReader();
    if (reader.IsNull() || reader->TransientProcess().IsNull()) return;
    const auto process = reader->TransientProcess();
    std::vector<std::pair<TopoDS_Shape, Standard_Integer>> exact, containers;
    for (int index = 1; index <= styles.NbStyles(); ++index)
    {
        const auto style = styles.Style(index);
        if (style.IsNull() || style->Item().IsNull()) continue;
        Handle(StepVisual_Colour) surface, boundary, curve, render;
        Standard_Real transparency = 0;
        Standard_Boolean component = Standard_False;
        styles.GetColors(style, surface, boundary, curve, render, transparency, component);
        if (!(transparency > 0)) continue;
        const auto shape = TransferBRep::ShapeResult(process, style->Item());
        if (shape.IsNull()) continue;
        const double clamped = std::max(0.0, std::min(1.0, static_cast<double>(transparency)));
        const int alpha = static_cast<int>(std::lround(255.0 * (1.0 - clamped)));
        if (alpha >= 255) continue;
        (shape.ShapeType() == TopAbs_FACE ? exact : containers).emplace_back(shape, alpha);
    }
    for (const auto& item : exact) alphas.Bind(item.first, item.second);
    // A style on a solid or shell applies to its faces unless a face style overrides it.
    for (const auto& item : containers)
        for (TopExp_Explorer face(item.first, TopAbs_FACE); face.More(); face.Next())
            if (!alphas.IsBound(face.Current())) alphas.Bind(face.Current(), item.second);
}

Handle(TDocStd_Document) ReadDocument(const fs::path& path, bool readVisibility, FaceAlphaMap& alphas)
{
    std::ifstream input(path, std::ios::binary);
    if (!input) throw std::runtime_error("Cannot open the STEP file.");
    STEPCAFControl_Reader reader;
    reader.SetLayerMode(readVisibility);
    if (readVisibility) reader.SetSHUOMode(true);
    reader.SetPropsMode(false);
    if (reader.ReadStream("source.step", input) != IFSelect_RetDone)
        throw std::runtime_error("Invalid or unsupported STEP file.");

    const auto& session = reader.Reader().WS();
    constexpr const char* externalLinkError = "External STEP links require a self-contained STEP export.";
    std::vector<Handle(StepBasic_ProductDefinitionWithAssociatedDocuments)> linkedProducts;
    STEPConstruct_ExternRefs references(session);
    references.LoadExternRefs();
    for (int index = 1; index <= references.NbExternRefs(); ++index)
    {
        const char* file = references.FileName(index);
        if (!file || !*file) continue;
        const auto product = Handle(StepBasic_ProductDefinitionWithAssociatedDocuments)::DownCast(references.ProdDef(index));
        if (product.IsNull() || !references.DocFile(index).IsNull())
            throw std::runtime_error(externalLinkError);

        // AP203 uses the same entity for source document metadata and external
        // geometry links. Detach it in memory so OCCT transfers only local data.
        // Explicit CATIA provenance also occurs on datum-only products.
        if (!HasOnlyCatiaSourceDocuments(product)) linkedProducts.push_back(product);
        product->SetDocIds({});
    }

    Handle(TDocStd_Document) document = new TDocStd_Document("BinXCAF");
    XCAFDoc_DocumentTool::SetLengthUnit(document, 1.0, UnitsMethods_LengthUnit_Millimeter);
    XCAFDoc_ShapeTool::SetAutoNaming(false);
    const bool transferred = reader.Transfer(document);
    const auto& process = session->TransferReader()->TransientProcess();
    for (const auto& product : linkedProducts)
    {
        const auto shape = process.IsNull() ? TopoDS_Shape() : TransferBRep::ShapeResult(process, product);
        if (!TopExp_Explorer(shape, TopAbs_FACE).More() && !TopExp_Explorer(shape, TopAbs_EDGE).More() &&
            !TopExp_Explorer(shape, TopAbs_VERTEX).More())
            throw std::runtime_error(externalLinkError);
    }
    if (!transferred) throw std::runtime_error("STEP shape transfer failed.");
    LoadFaceAlphas(session, alphas);
    return document;
}

class Visibility
{
public:
    Visibility(const Handle(TDocStd_Document)& document, bool enabled)
    {
        if (enabled)
        {
            colors = XCAFDoc_DocumentTool::ColorTool(document->Main());
            layers = XCAFDoc_DocumentTool::LayerTool(document->Main());
        }
    }

    bool Enabled() const { return !colors.IsNull(); }

    bool Hidden(const TDF_Label& label) const
    {
        if (!Enabled()) return false;
        if (!colors->IsVisible(label)) return true;
        TDF_LabelSequence assigned;
        layers->GetLayers(label, assigned);
        return !assigned.IsEmpty() && std::none_of(assigned.begin(), assigned.end(),
            [this](const TDF_Label& layer) { return layers->IsVisible(layer); });
    }

    bool HiddenUsage(const TDF_LabelSequence& path) const
    {
        if (path.Length() < 2) return false;
        TDF_LabelSequence suffix;
        suffix.Append(path.Last());
        for (int index = path.Length() - 1; index >= 1; --index)
        {
            suffix.Prepend(path.Value(index));
            Handle(XCAFDoc_GraphNode) usage;
            if (XCAFDoc_ShapeTool::FindSHUO(suffix, usage) && !colors->IsVisible(usage->Label())) return true;
        }
        return false;
    }

private:
    Handle(XCAFDoc_ColorTool) colors;
    Handle(XCAFDoc_LayerTool) layers;
};

class ProductTree
{
public:
    ProductTree(const Handle(TDocStd_Document)& document, const Visibility& visibility) : visibility(visibility)
    {
        XCAFDoc_DocumentTool::ShapeTool(document->Main())->GetFreeShapes(roots);
        if (roots.IsEmpty()) throw std::runtime_error("The STEP file contains no products.");
    }

    Definitions Write(std::ostream* xml)
    {
        Definitions definitions;
        if (xml) *xml << "<?xml version=\"1.0\" encoding=\"UTF-8\"?><step version=\"1\">\n"
                      << std::setprecision(std::numeric_limits<double>::max_digits10);
        for (const auto& root : roots) Visit(root, xml, definitions, 0);
        if (xml) *xml << "</step>\n";
        return definitions;
    }

private:
    const Visibility& visibility;
    TDF_LabelSequence roots;
    TDF_LabelSequence componentPath;
    int occurrences = 0;

    void Visit(const TDF_Label& occurrence, std::ostream* xml, Definitions& definitions, int depth)
    {
        if (depth > 100 || ++occurrences > 100000)
            throw std::runtime_error("The STEP assembly exceeds the supported nesting or occurrence count.");
        TDF_Label definition;
        if (!XCAFDoc_ShapeTool::GetReferredShape(occurrence, definition)) definition = occurrence;
        const bool assembly = XCAFDoc_ShapeTool::IsAssembly(definition);
        const auto id = DefinitionId(definition);
        if (!assembly) definitions.emplace(id, definition);
        const bool trackUsage = xml && visibility.Enabled() && depth > 0;
        if (trackUsage) componentPath.Append(occurrence);
        if (xml)
        {
            auto definitionName = Name(definition);
            if (definitionName.empty()) definitionName = (assembly ? "Assembly " : "Part ") + id;
            *xml << (assembly ? "<assembly" : "<part") << " name=\"" << Xml(Name(occurrence))
                 << "\" definitionName=\"" << Xml(definitionName) << "\" frame=\"";
            const auto transform = XCAFDoc_ShapeTool::GetLocation(occurrence).Transformation();
            for (int col = 1; col <= 4; ++col)
                for (int row = 1; row <= 3; ++row)
                    *xml << transform.Value(row, col) << (col == 4 && row == 3 ? "\"" : " ");
            if (visibility.Hidden(occurrence) || (occurrence != definition && visibility.Hidden(definition)) ||
                visibility.HiddenUsage(componentPath)) *xml << " hidden=\"1\"";
            if (!assembly)
            {
                const auto shape = XCAFDoc_ShapeTool::GetShape(definition);
                const bool hasFaces = !shape.IsNull() && TopExp_Explorer(shape, TopAbs_FACE).More();
                *xml << " definition=\"" << id << "\" mesh=\"" << (hasFaces ? 1 : 0) << "\"/>\n";
            }
            else *xml << ">\n";
        }
        if (assembly)
        {
            TDF_LabelSequence components;
            XCAFDoc_ShapeTool::GetComponents(definition, components);
            for (const auto& component : components) Visit(component, xml, definitions, depth + 1);
            if (xml) *xml << "</assembly>\n";
        }
        if (trackUsage) componentPath.Remove(componentPath.Length());
    }
};

template<class T> void Put(std::ostream& output, T value)
{
    output.write(reinterpret_cast<const char*>(&value), sizeof(T));
}

std::array<std::uint8_t, 3> ToRgb(const Quantity_Color& color)
{
    double r, g, b;
    color.Values(r, g, b, Quantity_TOC_sRGB);
    return { static_cast<std::uint8_t>(std::lround(255 * r)), static_cast<std::uint8_t>(std::lround(255 * g)),
             static_cast<std::uint8_t>(std::lround(255 * b)) };
}

bool WriteFace(std::ostream& output, const TopoDS_Face& face, const std::array<std::uint8_t, 4>& color)
{
    // Build the face record in memory first. A broken face must not leave a
    // partial group in the part mesh; the caller writes only complete records.
    std::string record;
    try
    {
        TopLoc_Location location;
        const auto& mesh = BRep_Tool::Triangulation(face, location);
        if (mesh.IsNull() || mesh->NbNodes() < 3 || mesh->NbTriangles() == 0) return false;
        bool useNormals = false;
        try
        {
            BRepLib_ToolTriangulatedShape::ComputeNormals(face, mesh);
            useNormals = mesh->HasNormals();
        }
        catch (const Standard_Failure&) {} // The JT worker can derive normals from the triangles.
        const auto transform = location.Transformation();
        const bool reversed = face.Orientation() == TopAbs_REVERSED;
        const bool reverseWinding = reversed != transform.IsNegative();
        std::vector<gp_Pnt> points;
        points.reserve(mesh->NbNodes());
        for (int i = 1; i <= mesh->NbNodes(); ++i)
            points.push_back(mesh->Node(i).Transformed(transform));
        std::vector<std::array<std::int32_t, 3>> triangles;
        triangles.reserve(mesh->NbTriangles());
        for (int i = 1; i <= mesh->NbTriangles(); ++i)
        {
            int a, b, c;
            mesh->Triangle(i).Get(a, b, c);
            if (a < 1 || b < 1 || c < 1 || a > mesh->NbNodes() || b > mesh->NbNodes() || c > mesh->NbNodes())
                continue;
            if (reverseWinding) std::swap(b, c);
            const auto& p = points.at(a - 1);
            if (gp_Vec(p, points.at(b - 1)).Crossed(gp_Vec(p, points.at(c - 1))).SquareMagnitude() > 0)
                triangles.push_back({a - 1, b - 1, c - 1});
        }
        if (triangles.empty()) return false;
        std::ostringstream buffer(std::ios::binary);
        Put(buffer, std::int32_t(points.size()));
        Put(buffer, std::int32_t(triangles.size()));
        for (auto component : color) Put(buffer, component);
        for (int i = 1; i <= mesh->NbNodes(); ++i)
        {
            const auto& point = points[i - 1];
            Put(buffer, point.X()); Put(buffer, point.Y()); Put(buffer, point.Z());
            gp_Dir normal;
            bool hasNormal = false;
            if (useNormals)
            {
                try
                {
                    normal = mesh->Normal(i).Transformed(transform);
                    if (reversed) normal.Reverse();
                    hasNormal = true;
                }
                catch (const Standard_Failure&) {}
            }
            Put(buffer, hasNormal ? normal.X() : 0.0);
            Put(buffer, hasNormal ? normal.Y() : 0.0);
            Put(buffer, hasNormal ? normal.Z() : 0.0);
        }
        for (const auto& triangle : triangles)
            for (auto index : triangle) Put(buffer, index);
        record = buffer.str();
    }
    catch (const Standard_Failure&) { return false; }
    catch (const std::exception&) { return false; }
    catch (...) { return false; }
    output.write(record.data(), static_cast<std::streamsize>(record.size()));
    return true;
}

struct MeshCoverage
{
    int written = 0;
    int missing = 0;
};

TopoDS_Shape VisibleGeometry(const TopoDS_Shape& shape, const TDF_Label& definition, const Visibility& visibility,
                             TopTools_MapOfShape& hiddenFaces)
{
    const auto localShape = shape.Located(TopLoc_Location());
    if (!visibility.Enabled()) return localShape;

    TDF_LabelSequence labels;
    XCAFDoc_ShapeTool::GetSubShapes(definition, labels);
    const auto toLocal = shape.Location().Inverted();
    for (const auto& label : labels)
    {
        if (!visibility.Hidden(label)) continue;
        const auto subshape = XCAFDoc_ShapeTool::GetShape(label);
        if (subshape.IsNull()) continue;
        for (TopExp_Explorer faces(subshape.Moved(toLocal), TopAbs_FACE); faces.More(); faces.Next())
            hiddenFaces.Add(faces.Current());
    }
    if (hiddenFaces.IsEmpty()) return localShape;

    BRep_Builder builder;
    TopoDS_Compound result;
    builder.MakeCompound(result);
    for (TopExp_Explorer faces(localShape, TopAbs_FACE); faces.More(); faces.Next())
        if (!hiddenFaces.Contains(faces.Current())) builder.Add(result, faces.Current());
    if (result.NbChildren() == 0) throw std::runtime_error("All faces of the STEP part are hidden.");
    return result;
}

MeshCoverage WriteMesh(const fs::path& file, const TDF_Label& definition, const Handle(XCAFDoc_ColorTool)& colors,
                       const FaceAlphaMap& alphas, const Visibility& visibility)
{
    const auto original = XCAFDoc_ShapeTool::GetShape(definition);
    TopTools_MapOfShape hiddenFaces;
    const auto shape = VisibleGeometry(original, definition, visibility, hiddenFaces);
    // Absolute positional deflection is in millimeters; angular deflection is radians.
    try
    {
        BRepMesh_IncrementalMesh mesher(shape, 0.05, false, 0.20, true);
    }
    catch (const Standard_Failure&) {}
    catch (const std::exception&) {}
    catch (...) {}
    Quantity_Color base(0.75, 0.75, 0.75, Quantity_TOC_sRGB);
    if (!colors->GetColor(definition, XCAFDoc_ColorSurf, base))
        colors->GetColor(definition, XCAFDoc_ColorGen, base);
    std::ofstream output(file, std::ios::binary);
    output.exceptions(std::ios::badbit | std::ios::failbit);
    output.write("TXSTPM03", 8);
    MeshCoverage coverage;
    // Filtering can flatten the meshing compound. Walk the original topology
    // with accumulated locations and orientations, keeping inner shells in their solid.
    int ordinal = 0;
    auto writeBody = [&](const auto& visit, const TopoDS_Shape& body) -> void
    {
        const auto type = body.ShapeType();
        if (type == TopAbs_COMPOUND || type == TopAbs_COMPSOLID)
        {
            for (TopoDS_Iterator it(body); it.More(); it.Next()) visit(visit, it.Value());
            return;
        }
        if (type != TopAbs_SOLID && type != TopAbs_SHELL && type != TopAbs_FACE) return;
        Put(output, std::int32_t(type == TopAbs_SOLID ? -1 : type == TopAbs_SHELL ? -2 : -3));
        Put(output, std::int32_t(++ordinal));
        for (TopExp_Explorer explorer(body, TopAbs_FACE); explorer.More(); explorer.Next())
        {
            const auto& face = TopoDS::Face(explorer.Current());
            if (hiddenFaces.Contains(face)) continue;
            auto color = base;
            if (!colors->GetColor(face, XCAFDoc_ColorSurf, color))
                colors->GetColor(face, XCAFDoc_ColorGen, color);
            const auto rgb = ToRgb(color);
            const auto bound = alphas.IsBound(face);
            const std::array<std::uint8_t, 4> rgba{ rgb[0], rgb[1], rgb[2],
                bound ? static_cast<std::uint8_t>(alphas.Find(face)) : static_cast<std::uint8_t>(255) };
            if (!WriteFace(output, face, rgba))
            {
                try { BRepMesh_IncrementalMesh mesher(face, 0.05, false, 0.20, true); }
                catch (const Standard_Failure&) {}
                catch (const std::exception&) {}
                catch (...) {}
                if (!WriteFace(output, face, rgba))
                {
                    ++coverage.missing;
                    continue;
                }
            }
            ++coverage.written;
        }
    };
    writeBody(writeBody, original.Located(TopLoc_Location()));
    if (coverage.written == 0) throw std::runtime_error("The STEP part contains no drawable triangles.");
    Put(output, std::int32_t(0));
    output.close();
    return coverage;
}

void WriteMeshes(const Handle(TDocStd_Document)& document, ProductTree& tree,
                 const fs::path& selection, const fs::path& folder, const FaceAlphaMap& alphas,
                 const Visibility& visibility)
{
    const auto definitions = tree.Write(nullptr);
    const auto colors = XCAFDoc_DocumentTool::ColorTool(document->Main());
    std::ifstream list(selection);
    if (!list) throw std::runtime_error("Cannot read the selected STEP definitions.");
    for (std::string id; std::getline(list, id);)
    {
        const auto item = definitions.find(id);
        if (item == definitions.end()) throw std::runtime_error("A selected STEP definition is no longer available.");
        const auto pending = folder / (id + ".pending");
        std::string error;
        try
        {
            const auto coverage = WriteMesh(pending, item->second, colors, alphas, visibility);
            if (coverage.missing != 0)
            {
                std::ofstream warning(folder / (id + ".warning"), std::ios::binary);
                warning.exceptions(std::ios::badbit | std::ios::failbit);
                warning << coverage.written << ' ' << coverage.missing;
                warning.close();
            }
            fs::rename(pending, folder / (id + ".mesh"));
            continue;
        }
        catch (const Standard_Failure& failure)
        {
            const char* message = failure.GetMessageString();
            error = message ? message : "STEP part tessellation failed.";
        }
        catch (const std::exception& failure) { error = failure.what(); }
        fs::remove(pending);
        std::ofstream diagnostic(folder / (id + ".error"), std::ios::binary);
        diagnostic << error;
    }
}
}

int wmain(int argc, wchar_t* argv[])
{
    try
    {
        const std::wstring command = argc > 1 ? argv[1] : L"";
        const bool readTree = command == L"tree" || command == L"visible-tree";
        const bool readMeshes = command == L"mesh" || command == L"visible-mesh";
        if (!(readTree && argc == 4) && !(readMeshes && argc == 5))
            throw std::runtime_error("Expected [visible-]tree <STEP> <XML> or [visible-]mesh <STEP> <selection> <folder>.");
        const bool readVisibility = command == L"visible-tree" || command == L"visible-mesh";
        FaceAlphaMap faceAlphas;
        const auto document = ReadDocument(argv[2], readVisibility, faceAlphas);
        const Visibility visibility(document, readVisibility);
        ProductTree tree(document, visibility);
        if (readTree)
        {
            std::ofstream output(fs::path(argv[3]), std::ios::binary);
            output.exceptions(std::ios::badbit | std::ios::failbit);
            tree.Write(&output);
            output.close();
        }
        else WriteMeshes(document, tree, argv[3], argv[4], faceAlphas, visibility);
        return 0;
    }
    catch (const Standard_Failure& error)
    {
        const char* message = error.GetMessageString();
        std::cerr << (message ? message : "STEP processing failed.") << '\n';
    }
    catch (const std::exception& error) { std::cerr << error.what() << '\n'; }
    return 1;
}
