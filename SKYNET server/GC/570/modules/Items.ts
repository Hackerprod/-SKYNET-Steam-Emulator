import {
    DotaEquipment,
    DotaItemStyle,
    GcContextBase,
    DotaRuntimeInventory,
    HandlerContext,
    RawMessageContext,
    gc
} from "../framework/gc";
import {
    CMsgClientToGCEquipItems,
    CMsgClientToGCEquipItemsResponse,
    CMsgClientToGCUnlockCrate,
    CMsgClientToGCUnlockCrateResponse,
    CMsgClientToGCUnlockItemStyle,
    CMsgClientToGCUnlockItemStyleResponse,
    CMsgClientToGCUnlockItemStyleResponse_EUnlockStyle,
    CMsgClientToGCUnpackBundle,
    CMsgClientToGCUnpackBundleResponse,
    CMsgClientToGCUnpackBundleResponse_EUnpackBundle,
    CMsgClientToGCSetItemStyle,
    CMsgClientToGCSetItemStyleResponse,
    CMsgDOTARedeemItem,
    CMsgDOTARedeemItemResponse,
    CMsgDOTARedeemItemResponse_EResultCode,
    CMsgGenericResult,
    CMsgSOCacheSubscriptionRefresh,
    CSOEconItem,
    CMsgSOMultipleObjects_SingleObject,
    CMsgSOSingleObject,
    CMsgSetItemPositions,
    CMsgUseItem,
    CMsgClientToGCSetItemStyleResponse_ESetStyle,
    EGCMsgUseItemResponse,
    Msg,
    Proto,
    Routes
} from "../generated/dota";
import {
    ECON_ITEM_TYPE_ID,
    ECON_SERVICE_ID,
    OWNER_TYPE_STEAM_ID,
    buildDotaItemInstanceId,
    buildEconItem,
    equipmentForDefIndex
} from "./InventorySos";
import { queueCurrentLobbyServer as queueCurrentLobbyServerMessage } from "./Lobby";

// CMsgAdjustItemEquippedState.style_index / SetItemStyle: 255 means "no change".
const STYLE_KEEP = 255;
// DeleteItem's old GC reply is the legacy generic-result envelope, not the
// newer GCGenericResult alias exposed in the generated Msg table.
const LEGACY_GENERIC_RESULT_MESSAGE_ID = 7001;

export function registerItems(): void {
    const items = new Items();
    items.register();
}

export class Items {
    register(): void {
        gc.on(Routes.EquipItems, (ctx) => this.equipItems(ctx));
        gc.on(Routes.SetItemStyle, (ctx) => this.setItemStyle(ctx));
        gc.onMessage(Msg.SOCacheSubscriptionRefresh, (ctx) => this.cacheSubscriptionRefresh(ctx));
        gc.onMessage(Msg.GCDelete, (ctx) => this.deleteItem(ctx));
        gc.onMessage(Msg.GCUseItemRequest, (ctx) => this.useItem(ctx));
        gc.onMessage(Msg.GCSetItemPositions, (ctx) => this.setItemPositions(ctx));
        gc.onMessage(Msg.ClientToGCUnlockItemStyle, (ctx) => this.unlockItemStyle(ctx));
        gc.onMessage(Msg.ClientToGCUnlockCrate, (ctx) => this.unlockCrate(ctx));
        gc.onMessage(Msg.ClientToGCUnpackBundle, (ctx) => this.unpackBundle(ctx));
        gc.onMessage(Msg.DOTARedeemItem, (ctx) => this.redeemItem(ctx));
    }

    private equipItems(ctx: HandlerContext<CMsgClientToGCEquipItems, CMsgClientToGCEquipItemsResponse>): boolean {
        const equips = ctx.request.equips ?? [];
        let changed: DotaEquipment[] = [];

        for (let i = 0; i < equips.length; i++) {
            const equip = equips[i];
            const itemId = equip.itemId ?? 0n;
            const heroId = equip.newClass ?? 0;
            const slotId = equip.newSlot ?? 0;
            const style = equip.styleIndex ?? STYLE_KEEP;
            const itemChanges = ctx.services.items.equipItem(itemId, heroId, slotId, style);
            changed = appendEquipment(changed, itemChanges);
        }

        const inventory = ctx.services.items.getInventory();
        if (changed.length > 0) {
            // Equipping is not complete after persistence. The local client must
            // receive an econ SO delta so its armory/loadout cache reflects the
            // new CSOEconItem.equippedState immediately.
            const changedDefIndexes = distinctChangedDefIndexes(changed);
            this.sendClientEquipChanges(ctx, inventory, changedDefIndexes);
            // If the player is already tied to a lobby game server, the same
            // item objects must be queued to that server SteamID. The dedicated
            // server uses this cache to render cosmetics once heroes spawn.
            this.queueServerItemChanges(ctx, inventory, changedDefIndexes);
        }

        ctx.reply({ soCacheVersionId: inventory.version });
        return true;
    }

    private setItemStyle(ctx: HandlerContext<CMsgClientToGCSetItemStyle, CMsgClientToGCSetItemStyleResponse>): boolean {
        const itemId = ctx.request.itemId ?? 0n;
        const style = ctx.request.styleIndex ?? STYLE_KEEP;
        const changed = ctx.services.items.setItemStyle(itemId, style);
        if (changed !== null) {
            this.sendStyleChange(ctx, changed);
        }

        ctx.reply({
            response:
                changed !== null
                    ? CMsgClientToGCSetItemStyleResponse_ESetStyle.KSetStyleSucceeded
                    : CMsgClientToGCSetItemStyleResponse_ESetStyle.KSetStyleFailed
        });
        return true;
    }

    private sendStyleChange(ctx: GcContextBase, changed: DotaItemStyle): void {
        const inventory = ctx.services.items.getInventory();
        const defIndexes = [changed.defIndex];
        // Style changes affect the same CSOEconItem object as equip changes. Send
        // one update to the owner client, and to the current game server when the
        // item is equipped, so both caches agree on the selected variant.
        this.sendClientItemChanges(ctx, inventory, defIndexes);
        if (equipmentForDefIndex(inventory, changed.defIndex).length > 0) {
            this.queueServerItemChanges(ctx, inventory, defIndexes);
        }
    }

    private cacheSubscriptionRefresh(ctx: RawMessageContext): boolean {
        const request = ctx.decode(Proto.CMsgSOCacheSubscriptionRefresh) as CMsgSOCacheSubscriptionRefresh;
        const owner = request.ownerSoid;
        ctx.logger.info("SOCacheSubscriptionRefresh ownerType=" + (owner?.type ?? 0) + " ownerId=" + (owner?.id ?? 0n));
        return true;
    }

    private deleteItem(ctx: RawMessageContext): boolean {
        const itemId = readLegacyDeleteItemId(ctx.payload);
        ctx.logger.info("Items: DeleteItem itemId=" + itemId + " ignored=open-catalog");
        ctx.reply<CMsgGenericResult>(LEGACY_GENERIC_RESULT_MESSAGE_ID, Proto.CMsgGenericResult, { eresult: 1 });
        return true;
    }

    private useItem(ctx: RawMessageContext): boolean {
        const request = ctx.decode(Proto.CMsgUseItem) as CMsgUseItem;
        ctx.logger.info("Items: UseItem itemId=" + (request.itemId ?? 0n));
        ctx.reply<CMsgGenericResult>(Msg.GCUseItemResponse, Proto.CMsgGenericResult, {
            eresult: EGCMsgUseItemResponse.GCMsgUseItemResponseItemUsed
        });
        return true;
    }

    private setItemPositions(ctx: RawMessageContext): boolean {
        const request = ctx.decode(Proto.CMsgSetItemPositions) as CMsgSetItemPositions;
        const positions = request.itemPositions ?? [];
        ctx.logger.info("Items: SetItemPositions count=" + positions.length + " ignored=open-catalog");
        return true;
    }

    private unlockItemStyle(ctx: RawMessageContext): boolean {
        const request = ctx.decode(Proto.CMsgClientToGCUnlockItemStyle) as CMsgClientToGCUnlockItemStyle;
        const itemId = request.itemToUnlock ?? 0n;
        const style = request.styleIndex ?? STYLE_KEEP;
        const changed = ctx.services.items.unlockItemStyle(itemId, style);
        if (changed !== null) {
            this.sendStyleChange(ctx, changed);
        }

        ctx.reply<CMsgClientToGCUnlockItemStyleResponse>(
            Msg.ClientToGCUnlockItemStyleResponse,
            Proto.CMsgClientToGCUnlockItemStyleResponse,
            {
                itemId,
                styleIndex: style,
                response:
                    changed !== null
                        ? CMsgClientToGCUnlockItemStyleResponse_EUnlockStyle.KUnlockStyleSucceeded
                        : CMsgClientToGCUnlockItemStyleResponse_EUnlockStyle.KUnlockStyleFailedPreReq
            }
        );
        return true;
    }

    private unlockCrate(ctx: RawMessageContext): boolean {
        const request = ctx.decode(Proto.CMsgClientToGCUnlockCrate) as CMsgClientToGCUnlockCrate;
        ctx.logger.info(
            "Items: UnlockCrate crateItemId=" + (request.crateItemId ?? 0n) + " keyItemId=" + (request.keyItemId ?? 0n)
        );
        ctx.reply<CMsgClientToGCUnlockCrateResponse>(
            Msg.ClientToGCUnlockCrateResponse,
            Proto.CMsgClientToGCUnlockCrateResponse,
            {
                result: 0,
                grantedItems: []
            }
        );
        return true;
    }

    private unpackBundle(ctx: RawMessageContext): boolean {
        const request = ctx.decode(Proto.CMsgClientToGCUnpackBundle) as CMsgClientToGCUnpackBundle;
        ctx.logger.info("Items: UnpackBundle itemId=" + (request.itemId ?? 0n));
        ctx.reply<CMsgClientToGCUnpackBundleResponse>(
            Msg.ClientToGCUnpackBundleResponse,
            Proto.CMsgClientToGCUnpackBundleResponse,
            {
                response: CMsgClientToGCUnpackBundleResponse_EUnpackBundle.KUnpackBundleSucceeded,
                unpackedItemIds: [],
                unpackedItemDefIndexes: []
            }
        );
        return true;
    }

    private redeemItem(ctx: RawMessageContext): boolean {
        const request = ctx.decode(Proto.CMsgDOTARedeemItem) as CMsgDOTARedeemItem;
        ctx.logger.info(
            "Items: RedeemItem purchaseDef=" +
                (request.purchaseDef ?? 0) +
                " currencyId=" +
                (request.currencyId ?? 0n) +
                " ignored=open-catalog"
        );
        ctx.reply<CMsgDOTARedeemItemResponse>(Msg.DOTARedeemItemResponse, Proto.CMsgDOTARedeemItemResponse, {
            response: CMsgDOTARedeemItemResponse_EResultCode.KSucceeded
        });
        return true;
    }

    private sendClientEquipChanges(ctx: GcContextBase, inventory: DotaRuntimeInventory, defIndexes: number[]): void {
        const objectsModified = this.buildChangedObjects(ctx, inventory, defIndexes);
        if (objectsModified.length === 0) {
            return;
        }

        // Same structure the real GC sends after a 2569 (captured with the real
        // Steam): one SO create (21) per item that holds equipment and one SO
        // destroy (23) per item that lost its last binding, in request order; then
        // two CMsgSOMultipleObjects (26): first the items that are equipped now,
        // then every changed item (the destroyed ones come back unequipped, which
        // is how the client cache ends up with the old holder unequipped).
        const equippedDefIndexes: number[] = [];
        for (let i = 0; i < defIndexes.length; i++) {
            const defIndex = defIndexes[i];
            const item = ctx.services.items.getCatalogItem(defIndex);
            if (item === null) {
                continue;
            }

            const equipment = equipmentForDefIndex(inventory, defIndex);
            if (equipment.length === 0) {
                ctx.send(
                    Msg.SOSingleObjectDestroyed,
                    Proto.CMsgSOSingleObject,
                    this.buildSingleObject(ctx, inventory, { id: buildDotaItemInstanceId(inventory.steamId, defIndex) })
                );
            } else {
                equippedDefIndexes.push(defIndex);
                ctx.send(
                    Msg.SOSingleObject,
                    Proto.CMsgSOSingleObject,
                    this.buildSingleObject(ctx, inventory, buildEconItem(inventory, item, equipment))
                );
            }
        }

        ctx.send(Msg.SOCacheUpdated, Proto.CMsgSOMultipleObjects, {
            objectsModified: this.buildChangedObjects(ctx, inventory, equippedDefIndexes),
            version: inventory.version,
            ownerSoid: {
                type: OWNER_TYPE_STEAM_ID,
                id: inventory.steamId
            },
            serviceId: ECON_SERVICE_ID
        });
        ctx.send(Msg.SOCacheUpdated, Proto.CMsgSOMultipleObjects, {
            objectsModified,
            version: inventory.version,
            ownerSoid: {
                type: OWNER_TYPE_STEAM_ID,
                id: inventory.steamId
            },
            serviceId: ECON_SERVICE_ID
        });
    }

    private sendClientItemChanges(ctx: GcContextBase, inventory: DotaRuntimeInventory, defIndexes: number[]): void {
        const objectsModified = this.buildChangedObjects(ctx, inventory, defIndexes);
        if (objectsModified.length === 0) {
            return;
        }

        // Style changes: a plain CMsgSOMultipleObjects with the modified items.
        ctx.send(Msg.SOCacheUpdated, Proto.CMsgSOMultipleObjects, {
            objectsModified,
            version: inventory.version,
            ownerSoid: {
                type: OWNER_TYPE_STEAM_ID,
                id: inventory.steamId
            },
            serviceId: ECON_SERVICE_ID
        });
    }

    private queueServerItemChanges(ctx: GcContextBase, inventory: DotaRuntimeInventory, defIndexes: number[]): void {
        let queued = 0;
        let dropped = 0;
        for (let i = 0; i < defIndexes.length; i++) {
            const defIndex = defIndexes[i];
            const item = ctx.services.items.getCatalogItem(defIndex);
            if (item !== null) {
                const equipment = equipmentForDefIndex(inventory, defIndex);
                const itemId = buildDotaItemInstanceId(inventory.steamId, item.defIndex);
                if (equipment.length === 0) {
                    // Unequip path for the server cache. Destroying the previous
                    // object prevents a stale hero/slot binding from surviving
                    // when the replacement item arrives or the slot becomes empty.
                    if (
                        queueCurrentLobbyServerMessage(
                            ctx,
                            Msg.SOSingleObjectDestroyed,
                            ctx.encode(Proto.CMsgSOSingleObject, this.buildSingleObject(ctx, inventory, { id: itemId }))
                        )
                    ) {
                        queued++;
                    } else {
                        dropped++;
                    }
                }

                // Server-facing delta: a single type 1 CSOEconItem targeted at
                // the active lobby server SteamID. This is what makes equipped
                // cosmetics visible in-game, not just in the client's loadout UI.
                if (
                    queueCurrentLobbyServerMessage(
                        ctx,
                        Msg.SOSingleObject,
                        ctx.encode(
                            Proto.CMsgSOSingleObject,
                            this.buildSingleObject(ctx, inventory, buildEconItem(inventory, item, equipment))
                        )
                    )
                ) {
                    queued++;
                } else {
                    dropped++;
                }
            }
        }

        // The Dota server applies a create (21) for an object it already holds
        // from the initial subscribe poorly; the legacy GC always closed the
        // batch with one CMsgSOMultipleObjects (26) carrying the changed items.
        const objectsModified = this.buildChangedObjects(ctx, inventory, defIndexes);
        if (objectsModified.length > 0) {
            const payload = ctx.encode(Proto.CMsgSOMultipleObjects, {
                objectsModified,
                version: inventory.version,
                ownerSoid: {
                    type: OWNER_TYPE_STEAM_ID,
                    id: inventory.steamId
                },
                serviceId: ECON_SERVICE_ID
            });
            if (queueCurrentLobbyServerMessage(ctx, Msg.SOCacheUpdated, payload)) {
                queued++;
            } else {
                dropped++;
            }
        }

        if (dropped > 0) {
            // No lobby server registered yet: the delta is not lost, the initial
            // per-player send at GameServerInfo reads the current equipment.
            ctx.logger.info(
                "Items: equip delta not sent to a server (no lobby server registered) steam=" +
                    inventory.steamId +
                    " items=" +
                    defIndexes.length +
                    " dropped=" +
                    dropped +
                    "; initial server send will carry current equipment"
            );
        } else if (queued > 0) {
            ctx.logger.info(
                "Items: equip delta queued to lobby server steam=" +
                    inventory.steamId +
                    " items=" +
                    defIndexes.length +
                    " messages=" +
                    queued +
                    " (incl. 26 with " +
                    objectsModified.length +
                    " objects)"
            );
        }
    }

    private buildChangedObjects(
        ctx: GcContextBase,
        inventory: DotaRuntimeInventory,
        defIndexes: number[]
    ): CMsgSOMultipleObjects_SingleObject[] {
        const result: CMsgSOMultipleObjects_SingleObject[] = [];
        for (let i = 0; i < defIndexes.length; i++) {
            const defIndex = defIndexes[i];
            const item = ctx.services.items.getCatalogItem(defIndex);
            if (item !== null) {
                result.push({
                    typeId: ECON_ITEM_TYPE_ID,
                    objectData: ctx.encode(
                        Proto.CSOEconItem,
                        buildEconItem(inventory, item, equipmentForDefIndex(inventory, defIndex))
                    )
                });
            }
        }

        return result;
    }

    private buildSingleObject(
        ctx: GcContextBase,
        inventory: DotaRuntimeInventory,
        objectData: CSOEconItem
    ): CMsgSOSingleObject {
        return {
            typeId: ECON_ITEM_TYPE_ID,
            objectData: ctx.encode(Proto.CSOEconItem, objectData),
            version: inventory.version,
            ownerSoid: {
                type: OWNER_TYPE_STEAM_ID,
                id: inventory.steamId
            },
            serviceId: ECON_SERVICE_ID
        };
    }
}

function appendEquipment(left: DotaEquipment[], right: DotaEquipment[]): DotaEquipment[] {
    for (let i = 0; i < right.length; i++) {
        left.push(right[i]);
    }

    return left;
}

function distinctChangedDefIndexes(changed: DotaEquipment[]): number[] {
    const result: number[] = [];
    for (let i = 0; i < changed.length; i++) {
        const defIndex = changed[i].defIndex;
        if (defIndex === 0 || result.includes(defIndex)) {
            continue;
        }

        result.push(defIndex);
    }

    return result;
}

function readLegacyDeleteItemId(payload: Uint8Array): bigint {
    if (payload.length >= 26) {
        return readUInt64LittleEndian(payload, 18);
    }

    if (payload.length >= 8) {
        return readUInt64LittleEndian(payload, 0);
    }

    return 0n;
}

function readUInt64LittleEndian(payload: Uint8Array, offset: number): bigint {
    let value = 0n;
    for (let i = 0; i < 8; i++) {
        value |= BigInt(payload[offset + i]) << BigInt(i * 8);
    }

    return value;
}
