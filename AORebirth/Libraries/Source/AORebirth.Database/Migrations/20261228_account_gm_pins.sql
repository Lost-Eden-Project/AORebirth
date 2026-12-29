-- GM PINs: with AO_REBIRTH_GM_PIN_REQUIRED on, an account's GM roles (account_gm_roles) give nothing until its PIN is
-- entered after logging in. No row means no PIN, and roles that stay locked.
--
-- PinHash is what login.Password holds for a password: sha256:<iterations>:<salt, base64>:<hash, base64>, PBKDF2-HMAC-SHA256
-- (AORebirth.Core PasswordHash). The PIN itself (6 to 12 digits) is stored nowhere.
-- Failures, LastFailedAtUtc and LockedUntilUtc limit wrong PINs per account, over every engine.
-- UnlockedLogin is a hash of the login the PIN last unlocked; a new login has another.
--
-- Whoever writes a new PinHash also clears Failures, LastFailedAtUtc, LockedUntilUtc, UnlockedLogin and UnlockedAtUtc.
-- Additive: no existing table or row is changed.

CREATE TABLE IF NOT EXISTS `account_gm_pins` (
    `AccountId` INT NOT NULL,
    `PinHash` VARCHAR(100) NOT NULL,
    `SetAtUtc` DATETIME(6) NOT NULL,
    `SetBy` VARCHAR(64) NOT NULL,
    `Failures` INT NOT NULL DEFAULT 0,
    `LastFailedAtUtc` DATETIME(6) NULL,
    `LockedUntilUtc` DATETIME(6) NULL,
    `UnlockedLogin` CHAR(64) NULL,
    `UnlockedAtUtc` DATETIME(6) NULL,
    PRIMARY KEY (`AccountId`)
)
COMMENT='GM PIN (hashed) of each staff login account'
DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin
ENGINE=InnoDB;
