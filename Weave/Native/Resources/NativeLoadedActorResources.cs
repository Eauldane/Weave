using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using Weave.Core;
using SceneObject = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object;

namespace Weave;

internal sealed unsafe class NativeLoadedActorResources(ResourceRequestRouter router, NativeFileSnapshot snapshot, bool modelsOnly = false)
{
    private readonly HashSet<nint> seenHandles = [];
    private readonly List<LoadedResourceRoute> loaded = [];

    internal IReadOnlyList<LoadedResourceRoute> Read(SceneObject* root, ActorResourceRegistry registry, ActorResourceActor actor)
    {
        var visited = new HashSet<nint>();
        var pending = new Stack<nint>();
        pending.Push((nint)root);
        while (pending.TryPop(out var address))
        {
            if (!visited.Add(address)) continue;
            var node = (SceneObject*)address;
            if (node != root)
            {
                if (node->NextSiblingObject != null) pending.Push((nint)node->NextSiblingObject);
                if (node->PreviousSiblingObject != null) pending.Push((nint)node->PreviousSiblingObject);
                if (registry.FindModel(address) is { } owner && owner != actor) continue;
            }
            if (node->ChildObject != null) pending.Push((nint)node->ChildObject);
            if (node->GetObjectType() == ObjectType.CharacterBase) ReadCharacter((CharacterBase*)node);
        }
        return loaded;
    }

    internal static bool IsSlotRedirected(ResourceRequestRouter router, CharacterBase* character, int slot, NativeFileSnapshot snapshot)
    {
        if (character == null || slot >= character->SlotCount || character->Models == null || character->Models[slot] == null)
            return false;
        var model = character->Models[slot];
        if (IsRedirected((ResourceHandle*)model->ModelResourceHandle)) return true;
        if (model->Materials == null) return false;
        foreach (var entry in model->MaterialsSpan)
        {
            if (entry.Value == null || entry.Value->MaterialResourceHandle is null) continue;
            var material = entry.Value->MaterialResourceHandle;
            if (IsRedirected((ResourceHandle*)material)) return true;
            if (material->Textures == null) continue;
            foreach (var texture in material->TexturesSpan)
                if (IsRedirected((ResourceHandle*)texture.TextureResourceHandle)) return true;
        }
        return false;

        bool IsRedirected(ResourceHandle* handle) => handle != null && router.IsEquipmentRedirected(NativeResourceName.Read(handle), snapshot);
    }

    private void ReadCharacter(CharacterBase* character)
    {
        if (modelsOnly)
        {
            if (character->Models == null) return;
            for (var slot = 0; slot < character->SlotCount; slot++)
                if (character->Models[slot] != null) Add((ResourceHandle*)character->Models[slot]->ModelResourceHandle);
            return;
        }
        for (var slot = 0; slot < character->SlotCount; slot++)
        {
            if (character->IMCArray != null) Add((ResourceHandle*)character->IMCArray[slot]);
            if (character->MaterialAnimationPacks != null) Add(character->MaterialAnimationPacks[slot]);
            if (character->VfxResourceInstances != null)
            {
                var effect = character->VfxResourceInstances[slot];
                if (effect != null && effect->VfxResourceObject != null)
                    Add((ResourceHandle*)effect->VfxResourceObject->ApricotResourceHandle);
            }
            if (character->Models == null || character->Models[slot] is null) continue;
            var model = character->Models[slot];
            Add((ResourceHandle*)model->ModelResourceHandle);
            if (model->Materials == null) continue;
            foreach (var material in model->MaterialsSpan)
                if (material.Value != null) ReadMaterial(material.Value->MaterialResourceHandle);
        }

        Add((ResourceHandle*)character->EID);
        Add((ResourceHandle*)character->MaterialAnimationSkeleton);
        Add((ResourceHandle*)character->FacePapHandle);
        if (character->Skeleton != null && character->Skeleton->PartialSkeletons != null)
        {
            for (var i = 0; i < character->Skeleton->PartialSkeletonCount; i++)
            {
                Add((ResourceHandle*)character->Skeleton->PartialSkeletons[i].SkeletonResourceHandle);
                if (character->BonePhysicsModule != null && i < character->BonePhysicsModule->BonePhysicsResourceHandles.Length)
                    Add(character->BonePhysicsModule->BonePhysicsResourceHandles[i].Value);
                if (character->BoneKineDriverModule != null && i < character->BoneKineDriverModule->PartialSkeletonEntries.Length)
                    Add(character->BoneKineDriverModule->PartialSkeletonEntries[i].KineDriverResourceHandle);
            }
        }

        switch (character->GetModelType())
        {
            case CharacterBase.ModelType.Human:
                var human = (Human*)character;
                Add((ResourceHandle*)human->Decal);
                Add((ResourceHandle*)human->LegacyBodyDecal);
                foreach (var decal in human->SlotDecals) Add((ResourceHandle*)decal.Value);
                foreach (var material in human->SlotSkinMaterials) ReadMaterial(material.Value);
                break;
            case CharacterBase.ModelType.DemiHuman:
                foreach (var decal in ((Demihuman*)character)->SlotDecals) Add((ResourceHandle*)decal.Value);
                break;
            case CharacterBase.ModelType.Weapon:
                Add((ResourceHandle*)((Weapon*)character)->Decal);
                break;
            case CharacterBase.ModelType.Monster:
                Add((ResourceHandle*)((Monster*)character)->Decal);
                break;
        }
    }

    private void ReadMaterial(MaterialResourceHandle* material)
    {
        if (material == null || !Add((ResourceHandle*)material)) return;
        Add((ResourceHandle*)material->ShaderPackageResourceHandle);
        if (material->Textures == null) return;
        foreach (var texture in material->TexturesSpan) Add((ResourceHandle*)texture.TextureResourceHandle);
    }

    private bool Add(ResourceHandle* handle)
    {
        if (handle == null || !seenHandles.Add((nint)handle)) return false;
        if (router.TryRead(NativeResourceName.Read(handle), out var route, snapshot)) loaded.Add(new((nint)handle, route));
        return true;
    }
}
