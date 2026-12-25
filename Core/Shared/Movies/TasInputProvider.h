#pragma once
#include "pch.h"
#include "Shared/Interfaces/IInputProvider.h"
#include "Shared/Interfaces/INotificationListener.h"
#include "Utilities/SimpleLock.h"

class Emulator;
class BaseControlDevice;
class BaseControlManager;

//State block shared with the managed host (mirrored by TasProviderState in InputApi.cs).
struct TasProviderState
{
	int64_t PollBase;
	uint32_t BufferRows;
	uint32_t PollCounter;
	int32_t Frame;
	bool Enabled;
	bool EndReached;
	bool InputReadSoFar;
};

//Feeds a pre-loaded buffer of per-frame button masks into the SNES controllers (TAS playback).
//
//Row model: Frame F is the number of rows applied so far (the number of frames stepped from the start
//position). A poll applies the next row: the poll with index n applies row n - PollBase. SetPosition(F)
//stores PollBase = PollCounter - F, so the next poll applies row F. At a boot SetPosition(0) is the starting
//position: the boot poll that already happened applied no row, the first real poll (the vblank of the first
//frame) applies row 0 and the game reads it in the rest of that frame.
//Lag: row r is read by the game in the window from its poll to the next poll (BaseControlManager::GetLagLog),
//so its lag flag is final one frame after the row was applied; InputReadSoFar tells whether the window of the
//latest row already saw a read.
//
//Mask layout (same as the set_input mask of the MCP server):
//  a=1 b=2 x=4 y=8 l=16 r=32 up=64 down=128 left=256 right=512 select=1024 start=2048
//Rows hold PortCount masks (controller ports 0-7, see BaseControlManager::GetControlDeviceByIndex).
class TasInputProvider final : public IInputProvider, public INotificationListener
{
public:
	static constexpr uint32_t PortCount = 8;

private:
	Emulator* _emu = nullptr;
	SimpleLock _lock;

	vector<uint16_t> _rows;
	bool _enabled = false;
	bool _registered = false;
	bool _endReached = false;
	bool _autoStart = false;
	int64_t _pollBase = 0;

	BaseControlManager* GetControlManager();
	void ApplyMask(BaseControlDevice* device, uint16_t mask);

public:
	TasInputProvider(Emulator* emu);

	bool SetInput(BaseControlDevice* device) override;
	void ProcessNotification(ConsoleNotificationType type, void* parameter) override;

	void SetEnabled(bool enabled);

	//While enabled, every power cycle, game load and reset restarts the movie: the controllers then hold row 0 (SetPosition(0)
	//at the notification, when the new console exists). Used by the UI player, which cannot stop the console right after the reset.
	void SetAutoStart(bool autoStart);
	bool IsEnabled();

	//Replaces rows [startRow, startRow + rowCount) (the buffer grows with zero rows when needed)
	void SetRows(uint32_t startRow, uint32_t rowCount, const uint16_t* masks);
	void Truncate(uint32_t rowCount);

	//Declares that the controllers currently hold row `frameRow` (call after every reset, power cycle or state load)
	void SetPosition(int32_t frameRow);

	void GetState(TasProviderState* state);

	//Mask of a buffered row (0 when the row is outside the buffer)
	uint16_t GetMask(uint32_t row, uint32_t port);

	//out[i]: 0 = unknown, 1 = input read (no lag), 2 = lag, for rows [startRow, startRow + count)
	void GetLagLog(uint32_t startRow, uint32_t count, uint8_t* out);
};
