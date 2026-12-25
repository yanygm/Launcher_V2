using ExcData;
using KartRider;
using KartRider.Common.Network;
using KartRider.Common.Utilities;
using KartRider.IO.Packet;
using KartRider.Logging;
using KartRider_PacketName;
using Profile;
using RiderData;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Windows.Forms.Design;
using System.Xml;
using System.Xml.Linq;

namespace KartRider.Packet
{
    /// <summary>处理 <see cref="PacketName.PqKart12ChangeTuningSkill"/> 数据包。</summary>
    internal sealed class PqKart12ChangeTuningSkill : BuiltInPacketHandler
    {
        public override PacketName TargetPacket => PacketName.PqKart12ChangeTuningSkill;

        protected override bool Handle(SessionGroup session, InPacket inPacket)
        {
            short kart = inPacket.ReadShort();
            short sn = inPacket.ReadShort();
            short Skill = inPacket.ReadShort();
            short field = inPacket.ReadShort();

            // 2026-12-25 正式版：抓包4/5 证明 Change 末尾 short 不是拒绝码。
            // 抓包4（已占用槽）三次成功替换均回10；旧技能等级合计4+2+0退回后点数池从0恢复为6，
            // 新技能等级从0重新加点。抓包3/5（未占用槽首次装配）回0。
            // 因此按正常换装处理：替换旧技能时退旧等级点数、新技能等级归0，并回官服同形结果值。
            // 不再用上一版错误的“10=被禁用拒绝”；官服是否在服务端拒绝被锁候选还需专门抓包证明。
            var existing = V2Specs.GetLevel12List(session.Client.Nickname)
                .FirstOrDefault(x => x.ID == kart && x.SN == sn);

            short oldSkill = 0;
            short oldGrade = 0;
            if (existing != null)
            {
                switch (field)
                {
                    case 1: oldSkill = existing.Skill1; oldGrade = existing.SkillGrade1; break;
                    case 2: oldSkill = existing.Skill2; oldGrade = existing.SkillGrade2; break;
                    case 3: oldSkill = existing.Skill3; oldGrade = existing.SkillGrade3; break;
                }
            }

            short result;
            short newGrade;
            short newPoints;
            Kart12TuningRestrictions.ComputeChangeState(
                oldSkill, oldGrade, existing?.SkillPoints ?? (short)0, Skill,
                out result, out newGrade, out newPoints);

            using (OutPacket outPacket = new OutPacket("PrKart12ChangeTuningSkill"))
            {
                outPacket.WriteShort(kart);
                outPacket.WriteShort(sn);
                outPacket.WriteShort(field);
                outPacket.WriteShort(Skill);
                outPacket.WriteShort(result);
                session.Client.Send(outPacket);
            }

            if (existing != null && oldSkill != Skill)
            {
                short refundedGrade = oldSkill != 0 ? oldGrade : (short)0;
                KartExcData.AddLevel12List(session.Client.Nickname, kart, sn, -1, field, Skill, newGrade, newPoints);
                Log.Info($"[TuneRestrict] {session.Client.Nickname} 换装 kart={kart} sn={sn} field={field} oldSkill={oldSkill} newSkill={Skill} 退旧等级{refundedGrade}点 → SkillPoints={newPoints}，新技能等级=0，result={result}");
            }
            return true;
        }
    }
}
