package com.acfl.app.dev;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertNotEquals;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertThrows;

import java.util.List;
import java.util.Map;
import org.junit.Test;

public class DevIdentityTest {

    @Test
    public void headersNameTheTenantUserRoleAndApp() {
        DevIdentity identity = new DevIdentity("example", "Example Agency", "SH-01", "SH", "North SH");
        // The relay takes the client type only (android, ios, web) and adds the version itself.
        assertEquals(Map.of("X-Relay-Tenant", "example", "X-Relay-User", "SH-01", "X-Relay-Role", "SH",
                "X-Relay-Client", "android"), identity.headers());
    }

    @Test
    public void survivesSavingAndLoading() {
        DevIdentity identity = new DevIdentity("example", "Example Agency", "SO.07", "SO", null);
        assertEquals(identity, DevIdentity.decode(identity.encode()));
    }

    @Test
    public void aBrokenSavedValueIsForgotten() {
        assertNull(DevIdentity.decode(null));
        assertNull(DevIdentity.decode("garbage"));
        assertNull(DevIdentity.decode("{\"tenant\":\"example\",\"user\":\"bad code!\",\"role\":\"SH\"}"));
    }

    @Test
    public void refusesCodesAndRolesTheAgentWouldRefuse() {
        assertThrows(IllegalArgumentException.class, () -> new DevIdentity("example", "", "has space", "SH", null));
        assertThrows(IllegalArgumentException.class, () -> new DevIdentity("example", "", "SH-01", "OWNER", null));
        assertThrows(IllegalArgumentException.class, () -> new DevIdentity("example", "", "", "SH", null));
    }

    @Test
    public void describesItselfForTheChatTitle() {
        assertEquals("SH · SH-01 · North", new DevIdentity("example", "R", "SH-01", "SH", "North").describe());
        assertEquals("SH · SH-01", new DevIdentity("example", "R", "SH-01", "SH", "SH-01 (SH)").describe());
        assertEquals("SO · SO-07", new DevIdentity("example", "R", "SO-07", "SO", null).describe());
    }

    @Test
    public void readsTheTenantsIdentitiesFromTheRelayConfig() {
        String config = "{\"environment\":\"Development\",\"tenants\":["
                + "{\"key\":\"other\",\"displayName\":\"Other\",\"allowedIdentities\":[{\"userCode\":\"X1\",\"role\":\"SH\",\"label\":\"x\"}]},"
                + "{\"key\":\"example\",\"displayName\":\"Example Agency\",\"allowedIdentities\":["
                + "{\"userCode\":\"SH-01\",\"role\":\"SH\",\"label\":\"North SH\"},{\"userCode\":\"ASM-2\",\"role\":\"ASM\",\"label\":null}]}]}";
        DevIdentity.Tenant tenant = DevIdentity.tenantOf(config, "example");
        assertEquals("Example Agency", tenant.name());
        List<DevIdentity> identities = tenant.identities();
        assertEquals(2, identities.size());
        assertEquals(new DevIdentity("example", "Example Agency", "SH-01", "SH", "North SH"), identities.get(0));
        assertNull(identities.get(1).label());
    }

    @Test
    public void readsLocalUsersFromASetting() {
        List<DevIdentity> users = DevIdentity.parseList("example", "Example Agency", " SH:EX/0001, so:SO-7 ,bad, ADMIN:has space,,DEALER:D-9");
        assertEquals(List.of(
                new DevIdentity("example", "Example Agency", "EX/0001", "SH", null),
                new DevIdentity("example", "Example Agency", "SO-7", "SO", null),
                new DevIdentity("example", "Example Agency", "D-9", "DEALER", null)), users);
        assertEquals(List.of(), DevIdentity.parseList("example", "R", ""));
    }

    @Test
    public void anUnknownTenantIsAnError() {
        assertThrows(IllegalArgumentException.class, () -> DevIdentity.tenantOf("{\"tenants\":[]}", "example"));
    }

    @Test
    public void namesEveryRoleInFull() {
        assertEquals("Administrator", DevIdentity.roleName("ADMIN"));
        assertEquals("Sales Head", DevIdentity.roleName("SH"));
        assertEquals("Business Manager", DevIdentity.roleName("BM"));
        assertEquals("Zonal Manager", DevIdentity.roleName("ZM"));
        assertEquals("Zonal Sales Manager", DevIdentity.roleName("ZSM"));
        assertEquals("Area Sales Manager", DevIdentity.roleName("ASM"));
        assertEquals("Area Business Manager", DevIdentity.roleName("ABM"));
        assertEquals("Sales Officer", DevIdentity.roleName("SO"));
        assertEquals("Territory Sales Executive", DevIdentity.roleName("TSE"));
        assertEquals("Distributor", DevIdentity.roleName("MDD"));
        assertEquals("Sub-distributor", DevIdentity.roleName("SMD"));
        assertEquals("Dealer", DevIdentity.roleName("DEALER"));
        for (String role : DevIdentity.ROLES) {
            assertNotEquals(role, DevIdentity.roleName(role)); // every role has a full name
        }
        assertEquals("OWNER", DevIdentity.roleName("OWNER")); // unknown: the code itself
    }
}
