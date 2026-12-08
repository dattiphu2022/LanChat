CREATE TABLE SharedFolderGrants (
    OwnerNodeId TEXT NOT NULL,
    ShareId TEXT NOT NULL,
    ConversationId TEXT NOT NULL,
    OwnerUserId TEXT NOT NULL,
    RecipientNodeId TEXT NOT NULL,
    RecipientUserId TEXT NOT NULL,
    Name TEXT NOT NULL,
    Revoked INTEGER NOT NULL DEFAULT 0,
    PinnedAt INTEGER,
    Generation TEXT,
    UpdatedAt INTEGER,
    PRIMARY KEY (OwnerNodeId, ShareId)
);
CREATE INDEX IX_SharedFolderGrants_Conversation ON SharedFolderGrants(ConversationId, Revoked);

CREATE TABLE SharedFolderSources (
    ShareId TEXT NOT NULL PRIMARY KEY,
    Path TEXT NOT NULL,
    RootIdentity TEXT NOT NULL
);

CREATE TABLE SharedFolderGenerations (
    Id TEXT NOT NULL PRIMARY KEY,
    OwnerNodeId TEXT NOT NULL,
    ShareId TEXT NOT NULL,
    Bytes INTEGER NOT NULL
);
