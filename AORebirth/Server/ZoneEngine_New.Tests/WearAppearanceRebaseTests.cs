namespace ZoneEngine_New.Tests
{
    using System;
    using System.Collections.Generic;
    using System.Linq;

    using Microsoft.VisualStudio.TestTools.UnitTesting;

    using LostEden.Protocol.GameData;
    using LostEden.Protocol.Messages.N3Messages;

    using AORebirth.Enums;

    using ZoneEngine_New.Core.Characters;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Nanos;

    /// <summary>
    /// Worn appearance comes from the OnWear spells of the pages a character shows: armor and
    /// social for players, the single inventory for NPCs.
    /// </summary>
    [TestClass]
    public sealed class WearAppearanceRebaseTests
    {
        const int ArmorBody = 0x11;
        const int ArmorHead = 0x12;
        const int ArmorBack = 0x13;
        const int SocialBody = 0x31;
        const int ShowSocial = 0x20;
        const int SocialOnly = 0x40;

        [TestMethod]
        public void Worn_texture_spell_lands_in_player_textures_and_leaves_with_the_item()
        {
            Player player = TestWorld.CreatePlayer(1);
            player.Inventory.Armor.Add(ArmorBody, TextureItem(place: 2, textureId: 99101));

            player.Rebase();

            CollectionAssert.AreEqual(new[] { (2, 99101) }, Places(player));
            Assert.AreEqual(99101, player.BuildSpawnMessage().Textures[2].Id);

            player.Inventory.Armor.Remove(ArmorBody);
            player.Rebase();

            Assert.AreEqual(0, player.Textures.Count);
        }

        [TestMethod]
        public void Social_page_overlays_armor_only_while_the_social_flag_is_set()
        {
            Player player = TestWorld.CreatePlayer(2);
            player.Inventory.Armor.Add(ArmorBody, TextureItem(place: 2, textureId: 1111));
            player.Inventory.Armor.Add(ArmorBack, TextureItem(place: 3, textureId: 3333));
            player.Inventory.Social.Add(SocialBody, TextureItem(place: 2, textureId: 2222));
            player.Rebase();

            CollectionAssert.AreEqual(new[] { (2, 1111), (3, 3333) }, Places(player));

            player.TryApplyVisualFlags(ShowSocial);
            CollectionAssert.AreEqual(new[] { (2, 2222), (3, 3333) }, Places(player));

            player.TryApplyVisualFlags(ShowSocial | SocialOnly);
            CollectionAssert.AreEqual(new[] { (2, 2222) }, Places(player));

            player.TryApplyVisualFlags(0);
            CollectionAssert.AreEqual(new[] { (2, 1111), (3, 3333) }, Places(player));
        }

        [TestMethod]
        public void Visual_flag_change_is_persisted_as_a_stat()
        {
            Player player = TestWorld.CreatePlayer(3);

            Assert.IsTrue(player.TryApplyVisualFlags(ShowSocial));

            Assert.AreEqual(ShowSocial, player.Stats.Get(CharacterStat.VisualFlags));
            Assert.IsFalse(player.TryApplyVisualFlags(-1));
        }

        [TestMethod]
        public void Texture_spell_is_skipped_until_its_requirement_is_met()
        {
            Player player = TestWorld.CreatePlayer(4);
            Item item = TextureItem(place: 2, textureId: 4242);
            item.Definition.SpellList[EventType.OnWear][0].Requirements =
            [
                new ItemRequirement
                {
                    StatNumber = (int)CharacterStat.Strength,
                    Operator = (int)Operator.GreaterThan,
                    Value = 50
                }
            ];
            player.Inventory.Armor.Add(ArmorBody, item);

            player.Stats.Set(CharacterStat.Strength, 10);
            player.Rebase();
            Assert.AreEqual(0, player.Textures.Count);

            player.Stats.Set(CharacterStat.Strength, 100);
            player.Rebase();
            CollectionAssert.AreEqual(new[] { (2, 4242) }, Places(player));
        }

        [TestMethod]
        public void Worn_head_mesh_takes_the_head_slot_from_the_head_mesh_stat()
        {
            Player player = TestWorld.CreatePlayer(5);
            player.Stats.Set(CharacterStat.HeadMesh, 40683);
            player.Rebase();
            Assert.AreEqual(40683u, HeadSlotMesh(player));

            player.Inventory.Armor.Add(ArmorHead, MeshItem(FunctionType.HeadMesh, meshId: 12345));
            player.Rebase();
            Assert.AreEqual(12345u, player.Meshes.Single(mesh => mesh.Position == 0 && mesh.Layer == (byte)MeshLayer.Helmet).Id);

            player.Inventory.Armor.Remove(ArmorHead);
            player.Rebase();
            Assert.AreEqual(40683u, HeadSlotMesh(player));
        }

        [TestMethod]
        public void Buff_head_mesh_overlays_the_helmet_and_preserves_the_base_head_and_other_meshes()
        {
            Player player = TestWorld.CreatePlayer(10);
            player.Stats.Set(CharacterStat.HeadMesh, 40683);
            player.Inventory.Armor.Add(ArmorHead, MeshItem(FunctionType.HeadMesh, meshId: 12345));
            player.Inventory.Armor.Add(ArmorBack, MeshItem(FunctionType.BackMesh, meshId: 777));
            ApplyHeadMeshBuff(player, 5100, new ItemSpell
            {
                FunctionType = (int)FunctionType.HeadMesh,
                Arguments = [42, 88111]
            });

            Mesh[] meshes = player.BuildSpawnMessage().Meshes;
            Mesh helmet = meshes.Single(mesh => mesh.Position == 0 && mesh.Layer == (byte)MeshLayer.Helmet);
            Assert.AreEqual(88111u, helmet.Id);
            Assert.AreEqual(42, helmet.OverrideTextureId);
            Assert.AreEqual(40683u, meshes.Single(mesh => mesh.Position == 0
                && mesh.Layer == (byte)MeshLayer.Equipment).Id);
            Assert.IsTrue(meshes.Any(mesh => mesh.Position == 5 && mesh.Id == 777));
            Assert.AreEqual(88111u, player.BuildAppearanceUpdateMessage().Meshes.Single(mesh => mesh.Position == 0
                && mesh.Layer == (byte)MeshLayer.Helmet).Id);
            Assert.AreEqual(40683, player.Stats.Get(CharacterStat.HeadMesh, StatDetail.Base));
        }

        [TestMethod]
        public void Removing_a_head_mesh_buff_restores_the_helmet_equipped_while_the_buff_was_active()
        {
            Player player = TestWorld.CreatePlayer(11);
            player.Inventory.Armor.Add(ArmorHead, MeshItem(FunctionType.HeadMesh, meshId: 12345));
            ApplyHeadMeshBuff(player, 5101, new ItemSpell
            {
                FunctionType = (int)FunctionType.HeadMesh,
                Arguments = [0, 88111]
            });

            player.Inventory.Armor.Remove(ArmorHead);
            player.Inventory.Armor.Add(ArmorHead, MeshItem(FunctionType.HeadMesh, meshId: 54321));
            player.Rebase();
            Assert.AreEqual(88111u, player.BuildAppearanceUpdateMessage().Meshes.Single(mesh => mesh.Position == 0
                && mesh.Layer == (byte)MeshLayer.Helmet).Id);

            Assert.AreEqual(BuffRemovalOutcome.Removed,
                player.TryRemoveBuff(5101, BuffRemovalReason.Cancelled, out Buff? removed));
            Assert.AreEqual(5101, removed?.Id);
            player.Rebase();

            Assert.AreEqual(54321u, player.BuildSpawnMessage().Meshes.Single(mesh => mesh.Position == 0
                && mesh.Layer == (byte)MeshLayer.Helmet).Id);
            Assert.AreEqual(54321u, player.BuildAppearanceUpdateMessage().Meshes.Single(mesh => mesh.Position == 0
                && mesh.Layer == (byte)MeshLayer.Helmet).Id);
        }

        [TestMethod]
        public void Buff_head_mesh_is_recomputed_when_its_requirement_changes()
        {
            Player player = TestWorld.CreatePlayer(12);
            player.Stats.Set(CharacterStat.Strength, 10);
            player.Inventory.Armor.Add(ArmorHead, MeshItem(FunctionType.HeadMesh, meshId: 12345));
            ApplyHeadMeshBuff(player, 5102, new ItemSpell
            {
                FunctionType = (int)FunctionType.HeadMesh,
                Arguments = [0, 88111],
                Requirements = [new ItemRequirement
                {
                    StatNumber = (int)CharacterStat.Strength,
                    Operator = (int)Operator.GreaterThan,
                    Value = 50
                }]
            });

            Assert.AreEqual(12345u, player.BuildAppearanceUpdateMessage().Meshes.Single(mesh => mesh.Position == 0
                && mesh.Layer == (byte)MeshLayer.Helmet).Id);

            player.Stats.Set(CharacterStat.Strength, 100);
            player.Rebase();
            Assert.AreEqual(88111u, player.BuildAppearanceUpdateMessage().Meshes.Single(mesh => mesh.Position == 0
                && mesh.Layer == (byte)MeshLayer.Helmet).Id);

            player.Stats.Set(CharacterStat.Strength, 10);
            player.Rebase();
            Assert.AreEqual(12345u, player.BuildAppearanceUpdateMessage().Meshes.Single(mesh => mesh.Position == 0
                && mesh.Layer == (byte)MeshLayer.Helmet).Id);
        }

        [TestMethod]
        public void Malformed_buff_head_mesh_arguments_preserve_the_worn_helmet()
        {
            List<object>[] invalidArguments = [[], ["invalid"], [0, 0], [0, -1]];
            for (int i = 0; i < invalidArguments.Length; i++)
            {
                Player player = TestWorld.CreatePlayer(20 + i);
                player.Inventory.Armor.Add(ArmorHead, MeshItem(FunctionType.HeadMesh, meshId: 12345));
                ApplyHeadMeshBuff(player, 5200 + i, new ItemSpell
                {
                    FunctionType = (int)FunctionType.HeadMesh,
                    Arguments = invalidArguments[i]
                });

                Assert.AreEqual(12345u, player.BuildAppearanceUpdateMessage().Meshes.Single(mesh => mesh.Position == 0
                    && mesh.Layer == (byte)MeshLayer.Helmet).Id);
            }
        }

        [TestMethod]
        public void Wear_page_slot_decides_the_mesh_position()
        {
            Player player = TestWorld.CreatePlayer(6);
            player.Inventory.Armor.Add(ArmorBack, MeshItem(FunctionType.BackMesh, meshId: 777, overrideTextureId: 15888));
            player.Rebase();

            Mesh back = player.Meshes.Single();
            Assert.AreEqual(5, back.Position);
            Assert.AreEqual(777u, back.Id);
            Assert.AreEqual(15888, back.OverrideTextureId);
            Assert.AreEqual((byte)MeshLayer.Head, back.Layer, "pieces go on layer 0, as live sends them");
        }

        [TestMethod]
        public void Npc_wears_its_single_inventory_for_textures()
        {
            NpcCharacter npc = CreateNpc(7);
            npc.Equipment.Add(npc.Equipment.Offset, TextureItem(place: 4, textureId: 55501));

            npc.Rebase();

            CollectionAssert.AreEqual(new[] { (4, 55501) }, Places(npc));
        }

        [TestMethod]
        public void Spawn_textures_survive_a_rebase_and_lose_only_the_places_worn_items_claim()
        {
            NpcCharacter npc = CreateNpc(8);
            npc.SetSpawnTexture(0, 0);
            npc.SetSpawnTexture(1, 247966);
            npc.Equipment.Add(npc.Equipment.Offset, TextureItem(place: 1, textureId: 31337));

            npc.Rebase();

            CollectionAssert.AreEqual(new[] { (0, 0), (1, 31337) }, Places(npc));

            npc.Equipment.Remove(npc.Equipment.Offset);
            npc.Rebase();

            CollectionAssert.AreEqual(new[] { (0, 0), (1, 247966) }, Places(npc));
        }

        [TestMethod]
        public void Repeated_rebases_neither_duplicate_nor_drop_worn_appearance()
        {
            Player player = TestWorld.CreatePlayer(9);
            player.Inventory.Armor.Add(ArmorBody, TextureItem(place: 2, textureId: 99101));
            player.Inventory.Armor.Add(ArmorBack, MeshItem(FunctionType.BackMesh, meshId: 777));

            player.Rebase();
            player.Rebase();
            player.Rebase();

            CollectionAssert.AreEqual(new[] { (2, 99101) }, Places(player));
            Assert.AreEqual(777u, player.Meshes.Single().Id);
            // A rebase that changed nothing must not leave an announce pending.
            Assert.IsFalse(player.ConsumeAppearanceDirty());
        }

        const int SocialBack = 0x33;

        /// <summary>Request 211: a back slot suit is textures only, and the clothes in later slots replaced it.</summary>
        [TestMethod]
        public void A_back_suit_covers_the_clothing_on_its_page_until_it_is_taken_off()
        {
            Player player = TestWorld.CreatePlayer(40);
            player.Inventory.Armor.Add(ArmorChest, TextureItem(place: 2, textureId: 1111));
            player.Inventory.Armor.Add(ArmorLegs, TextureItem(place: 3, textureId: 1112));
            player.Inventory.Armor.Add(ArmorFeet, TextureItem(place: 4, textureId: 1113));
            player.Inventory.Armor.Add(ArmorBack, SuitItem((2, 2221), (3, 2222)));
            player.Rebase();

            (int, int)[] suited = [(2, 2221), (3, 2222), (4, 1113)];
            CollectionAssert.AreEquivalent(suited, Places(player));
            Assert.AreEqual(2222, player.BuildSpawnMessage().Textures[3].Id, "other players see the suit too");
            Assert.IsFalse(player.WearsRobeShape, "a suit does not change the body shape");

            player.Inventory.Armor.Remove(ArmorBack);
            player.Rebase();
            CollectionAssert.AreEquivalent(new[] { (2, 1111), (3, 1112), (4, 1113) }, Places(player));
        }

        [TestMethod]
        public void A_back_suit_never_covers_a_later_page()
        {
            Player player = TestWorld.CreatePlayer(41);
            player.Inventory.Armor.Add(ArmorLegs, TextureItem(place: 3, textureId: 1112));
            player.Inventory.Armor.Add(ArmorBack, SuitItem((2, 2221), (3, 2222)));
            player.Inventory.Social.Add(SocialLegs, TextureItem(place: 3, textureId: 3333));
            player.TryApplyVisualFlags(ShowSocial);
            CollectionAssert.AreEquivalent(new[] { (2, 2221), (3, 3333) }, Places(player));

            player.Inventory.Social.Add(SocialBack, SuitItem((2, 4441), (3, 4442)));
            player.Rebase();
            CollectionAssert.AreEquivalent(new[] { (2, 4441), (3, 4442) }, Places(player));
        }

        [TestMethod]
        public void A_robe_still_covers_clothing_and_gives_the_robe_shape()
        {
            Player player = TestWorld.CreatePlayer(42);
            Item robe = SuitItem((2, 2221));
            robe.Definition.SpellList[EventType.OnWear].Add(
                new ItemSpell { FunctionType = (int)FunctionType.ChangeBodyMesh, Arguments = ["robe"] });
            player.Inventory.Armor.Add(ArmorLegs, TextureItem(place: 2, textureId: 1111));
            player.Inventory.Armor.Add(ArmorBack, robe);
            player.Rebase();

            CollectionAssert.AreEqual(new[] { (2, 2221) }, Places(player));
            Assert.IsTrue(player.WearsRobeShape);
        }

        const int ArmorChest = (int)ArmorSlots.Chest + 16;
        const int ArmorLegs = (int)ArmorSlots.Legs + 16;
        const int ArmorFeet = (int)ArmorSlots.Feet + 16;
        const int SocialLegs = ArmorLegs + 32;

        static Item SuitItem(params (int Place, int TextureId)[] textures)
        {
            Item item = TextureItem(textures[0].Place, textures[0].TextureId);
            foreach ((int place, int textureId) in textures.Skip(1))
                item.Definition.SpellList[EventType.OnWear].Add(
                    new ItemSpell { FunctionType = (int)FunctionType.Texture, Arguments = [textureId, place] });
            return item;
        }

        const int RightShoulderSlot = 20;
        const int LeftShoulderSlot = 22;
        const int ShowRightPad = 0x01;
        const int ShowLeftPad = 0x02;
        const int DoubleLeftPads = 0x08;
        const int DoubleRightPads = 0x10;

        [TestMethod]
        public void Right_only_pad_doubles_onto_the_empty_left_shoulder_while_double_right_is_on()
        {
            // Bug 1022: Frozen Shoulderpads 269896 (placement 16, right shoulder only) showed on the right only with
            // both shoulders visible and "Allow double right pads" on.
            Player player = TestWorld.CreatePlayer(30);
            player.Inventory.Armor.Add(RightShoulderSlot, PadItem(meshId: 269972, placement: 1 << 4));
            player.TryApplyVisualFlags(ShowRightPad | ShowLeftPad);

            CollectionAssert.AreEqual(new[] { (3, 269972u) }, ShoulderMeshes(player.BuildAppearanceUpdateMessage().Meshes));

            player.TryApplyVisualFlags(ShowRightPad | ShowLeftPad | DoubleRightPads);

            CollectionAssert.AreEqual(new[] { (3, 269972u), (4, 269972u) },
                ShoulderMeshes(player.BuildAppearanceUpdateMessage().Meshes));
            CollectionAssert.AreEqual(new[] { (3, 269972u), (4, 269972u) },
                ShoulderMeshes(player.BuildSpawnMessage().Meshes));

            // "Double left" alone does nothing for a right-slot pad.
            player.TryApplyVisualFlags(ShowRightPad | ShowLeftPad | DoubleLeftPads);
            CollectionAssert.AreEqual(new[] { (3, 269972u) }, ShoulderMeshes(player.BuildAppearanceUpdateMessage().Meshes));
        }

        [TestMethod]
        public void Left_pad_doubles_onto_the_empty_right_shoulder_while_double_left_is_on()
        {
            Player player = TestWorld.CreatePlayer(31);
            player.Inventory.Armor.Add(LeftShoulderSlot, PadItem(meshId: 41001, placement: 1 << 6));
            player.TryApplyVisualFlags(ShowRightPad | ShowLeftPad | DoubleLeftPads);

            CollectionAssert.AreEquivalent(new[] { (3, 41001u), (4, 41001u) },
                ShoulderMeshes(player.BuildAppearanceUpdateMessage().Meshes));
        }

        [TestMethod]
        public void A_pad_worn_on_each_shoulder_keeps_one_pad_per_shoulder_with_both_doubles_on()
        {
            Player player = TestWorld.CreatePlayer(32);
            player.Inventory.Armor.Add(RightShoulderSlot, PadItem(meshId: 41002, placement: (1 << 4) | (1 << 6)));
            player.Inventory.Armor.Add(LeftShoulderSlot, PadItem(meshId: 41003, placement: (1 << 4) | (1 << 6)));
            player.TryApplyVisualFlags(ShowRightPad | ShowLeftPad | DoubleRightPads | DoubleLeftPads);

            CollectionAssert.AreEquivalent(new[] { (3, 41002u), (4, 41003u) },
                ShoulderMeshes(player.BuildAppearanceUpdateMessage().Meshes));
        }

        [TestMethod]
        public void A_shoulder_visible_toggle_off_leaves_no_pad_on_that_shoulder()
        {
            Player player = TestWorld.CreatePlayer(33);
            player.Inventory.Armor.Add(RightShoulderSlot, PadItem(meshId: 269972, placement: 1 << 4));

            player.TryApplyVisualFlags(ShowRightPad | DoubleRightPads);
            CollectionAssert.AreEqual(new[] { (3, 269972u) }, ShoulderMeshes(player.BuildAppearanceUpdateMessage().Meshes));

            player.TryApplyVisualFlags(ShowLeftPad | DoubleRightPads);
            CollectionAssert.AreEqual(new[] { (4, 269972u) }, ShoulderMeshes(player.BuildAppearanceUpdateMessage().Meshes));

            player.TryApplyVisualFlags(DoubleRightPads);
            Assert.AreEqual(0, ShoulderMeshes(player.BuildAppearanceUpdateMessage().Meshes).Length);
        }

        [TestMethod]
        public void A_pad_toggle_rebuilds_the_look_without_a_rebase_and_persists_the_flags()
        {
            Player player = TestWorld.CreatePlayer(34);
            player.Inventory.Armor.Add(RightShoulderSlot, PadItem(meshId: 269972, placement: 1 << 4));
            player.TryApplyVisualFlags(ShowRightPad | ShowLeftPad);
            player.ConsumeAppearanceDirty();

            Assert.IsTrue(player.TryApplyVisualFlags(ShowRightPad | ShowLeftPad | DoubleRightPads));

            Assert.AreEqual(ShowRightPad | ShowLeftPad | DoubleRightPads, player.Stats.Get(CharacterStat.VisualFlags));
            CollectionAssert.AreEqual(new[] { (3, 269972u), (4, 269972u) }, ShoulderMeshes(player.Meshes));
        }

        /// <summary>Bug 372: retail lists a floating prop worn on a shoulder on the back attractor, never on the shoulder.</summary>
        [TestMethod]
        [DataRow(RightShoulderSlot)]
        [DataRow(LeftShoulderSlot)]
        [DataRow(RightShoulderSlot + 32)]
        [DataRow(LeftShoulderSlot + 32)]
        public void A_floating_prop_worn_on_a_shoulder_hangs_on_the_back(int slot)
        {
            Player player = TestWorld.CreatePlayer(35);
            Item prop = MeshItem(FunctionType.BackMesh, meshId: 292832);
            (slot >= SocialBody ? player.Inventory.Social : player.Inventory.Armor).Add(slot, prop);
            player.TryApplyVisualFlags(ShowRightPad | ShowLeftPad | DoubleRightPads | DoubleLeftPads | ShowSocial);

            foreach (IEnumerable<Mesh> meshes in new IEnumerable<Mesh>[] { player.BuildSpawnMessage().Meshes, player.BuildAppearanceUpdateMessage().Meshes })
                Assert.AreEqual(5, meshes.Single(mesh => mesh.Id == 292832u).Position, "one prop, on the back");
        }

        /// <summary>The back item, a prop on each shoulder and a real pad each keep their own mesh.</summary>
        [TestMethod]
        public void Shoulder_props_replace_neither_the_back_item_nor_each_other_nor_a_pad()
        {
            Player player = TestWorld.CreatePlayer(36);
            player.Inventory.Armor.Add(ArmorBack, MeshItem(FunctionType.BackMesh, meshId: 777));
            player.Inventory.Armor.Add(RightShoulderSlot, MeshItem(FunctionType.BackMesh, meshId: 292832));
            player.Inventory.Armor.Add(LeftShoulderSlot, MeshItem(FunctionType.BackMesh, meshId: 296507));
            player.TryApplyVisualFlags(ShowRightPad | ShowLeftPad);
            CollectionAssert.AreEquivalent(new[] { (5, 777u), (5, 292832u), (5, 296507u) }, All(player));

            // The visible toggle still goes by the slot the prop is worn in.
            player.TryApplyVisualFlags(ShowLeftPad);
            CollectionAssert.AreEquivalent(new[] { (5, 777u), (5, 296507u) }, All(player));

            player.Inventory.Armor.Remove(LeftShoulderSlot);
            player.Inventory.Armor.Add(LeftShoulderSlot, PadItem(meshId: 41003, placement: 1 << 6));
            player.TryApplyVisualFlags(ShowRightPad | ShowLeftPad);
            player.Rebase();
            CollectionAssert.AreEquivalent(new[] { (5, 777u), (5, 292832u), (4, 41003u) }, All(player));

            static (int, uint)[] All(Player player)
                => player.BuildAppearanceUpdateMessage().Meshes.Select(mesh => ((int)mesh.Position, mesh.Id)).Where(m => m.Id != 0).ToArray();
        }

        [TestMethod]
        public void A_free_prop_in_the_head_slot_stays_on_the_head()
        {
            Player player = TestWorld.CreatePlayer(37);
            player.Inventory.Armor.Add(ArmorHead, MeshItem(FunctionType.BackMesh, meshId: 291496));
            player.Rebase();
            Assert.AreEqual(0, player.BuildAppearanceUpdateMessage().Meshes.Single(mesh => mesh.Id == 291496u).Position);
        }

        static (int, uint)[] ShoulderMeshes(IEnumerable<Mesh> meshes)
            => meshes.Where(mesh => mesh.Position is 3 or 4).Select(mesh => ((int)mesh.Position, mesh.Id)).ToArray();

        static Item PadItem(int meshId, int placement)
        {
            Item item = MeshItem(FunctionType.Shouldermesh, meshId);
            item.Definition.Stats[CharacterStat.Slot] = placement;
            return item;
        }

        static (int, int)[] Places(Character character)
            => character.Textures.Select(texture => (texture.place, texture.Texture)).ToArray();

        static uint HeadSlotMesh(Player player)
        {
            SimpleCharFullUpdateMessage spawn = player.BuildSpawnMessage();
            return spawn.Meshes
                .Single(mesh => mesh.Position == 0 && mesh.Layer == (byte)MeshLayer.Equipment)
                .Id;
        }

        static NpcCharacter CreateNpc(int instance)
            => new(new Identity { Type = IdentityType.SimpleChar, Instance = instance }, new StubItemBuilder());

        static Item TextureItem(int place, int textureId)
            => WearItem(FunctionType.Texture, [textureId, place]);

        static Item MeshItem(FunctionType function, int meshId, int overrideTextureId = 0)
            => WearItem(function, [overrideTextureId, meshId]);

        static void ApplyHeadMeshBuff(Player player, int nanoId, ItemSpell spell)
        {
            Assert.AreEqual(BuffApplyDecision.Apply, player.TryApplyBuff(
                TestNanos.Create(nanoId, ncuCost: 0, canCancel: true, modifiers: [spell]),
                player.Identity,
                DateTime.UtcNow,
                out _,
                out _));
            player.Rebase();
        }

        static Item WearItem(FunctionType function, List<object> arguments)
            => new()
            {
                InstanceId = 1,
                LowId = 5000,
                HighId = 5000,
                Quality = 1,
                Definition = new ItemTemplate
                {
                    Id = 5000,
                    Name = "Appearance Item",
                    Quality = 1,
                    SpellList = new Dictionary<EventType, List<ItemSpell>>
                    {
                        [EventType.OnWear] =
                        [
                            new ItemSpell { FunctionType = (int)function, Arguments = arguments }
                        ]
                    }
                }
            };
    }
}
